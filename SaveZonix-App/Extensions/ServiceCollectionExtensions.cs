using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using SaveZonix.Data;
using SaveZonix.Services;
using StackExchange.Redis;
using StreamHelper.Controllers;
using StreamHelper.Services;
using Zonix.Core.Engines;

namespace SaveZonix.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSaveZonixServices(this IServiceCollection services, IConfiguration configuration)
    {
        // 0. Embedded SQLite Database (with WAL-safe Default Timeout)
        string sqliteDbPath = SaveZonixDbContext.GetDatabasePath();
        services.AddDbContext<SaveZonixDbContext>(options =>
        {
            options.UseSqlite($"Data Source={sqliteDbPath};Default Timeout=10");
        });

        services.AddHttpClient();
        services.AddSignalR();

        // 1. MongoDB Atlas Driver (Single shared client & database instance)
        string? mongoConnStr = configuration["MongoDb:ConnectionString"]
            ?? configuration.GetConnectionString("MongoDb")
            ?? Environment.GetEnvironmentVariable("MONGO_URI")
            ?? Environment.GetEnvironmentVariable("MONGODB_URI");
        string mongoDbName = configuration["MongoDb:DatabaseName"] ?? "SaveZonixDb";

        if (!string.IsNullOrWhiteSpace(mongoConnStr))
        {
            try
            {
                var mongoSettings = MongoClientSettings.FromConnectionString(mongoConnStr);
                mongoSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(8);
                mongoSettings.ConnectTimeout = TimeSpan.FromSeconds(8);

                var mongoClient = new MongoClient(mongoSettings);
                var mongoDb = mongoClient.GetDatabase(mongoDbName);

                services.AddSingleton<IMongoClient>(mongoClient);
                services.AddSingleton<IMongoDatabase>(mongoDb);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MongoDB Driver Init Notice] {ex.Message}");
            }
        }

        // 2. Cookie Authentication & Dedicated External OAuth Scheme
        var authBuilder = services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
            options.Cookie.Name = "SaveZonix.Auth";
            options.ExpireTimeSpan = TimeSpan.FromDays(30);
            options.LoginPath = "/Account/Login";
            options.LogoutPath = "/Account/Logout";
            options.AccessDeniedPath = "/Account/AccessDenied";
            options.SlidingExpiration = true;
            options.Events = new CookieAuthenticationEvents
            {
                OnValidatePrincipal = async context =>
                {
                    var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
                    if (string.IsNullOrWhiteSpace(email)) return;

                    var db = context.HttpContext.RequestServices.GetService<IMongoDatabase>();
                    if (db != null)
                    {
                        try
                        {
                            var users = db.GetCollection<BsonDocument>("users");
                            var norm = email.Trim().ToLowerInvariant();
                            var userDoc = await users.Find(
                                Builders<BsonDocument>.Filter.Or(
                                    Builders<BsonDocument>.Filter.Eq("email", norm),
                                    Builders<BsonDocument>.Filter.Eq("Email", norm))).FirstOrDefaultAsync();
                            if (userDoc != null &&
                                ((userDoc.TryGetValue("isActive", out var a1) && a1.IsBoolean && !a1.AsBoolean) ||
                                 (userDoc.TryGetValue("IsActive", out var a2) && a2.IsBoolean && !a2.AsBoolean)))
                            {
                                context.RejectPrincipal();
                                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                                return;
                            }
                        }
                        catch { }
                    }
                }
            };
        })
        .AddCookie(AccountController.ExternalAuthScheme, options =>
        {
            options.Cookie.HttpOnly = true;
            options.Cookie.Name = "SaveZonix.External";
            options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
        });

        var googleClientId = configuration["Authentication:Google:ClientId"] ?? Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID");
        var googleClientSecret = configuration["Authentication:Google:ClientSecret"] ?? Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET");

        if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret) && !googleClientId.Contains("YOUR_"))
        {
            authBuilder.AddGoogle(googleOptions =>
            {
                googleOptions.ClientId = googleClientId;
                googleOptions.ClientSecret = googleClientSecret;
                googleOptions.SignInScheme = AccountController.ExternalAuthScheme;
            });
        }

        // 3. Redis Distributed Cache (Non-blocking connect with short ConnectTimeout)
        var explicitRedisConn = configuration["Redis:ConnectionString"] ?? Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(explicitRedisConn))
        {
            try
            {
                var redisOpts = ConfigurationOptions.Parse(explicitRedisConn);
                redisOpts.AbortOnConnectFail = false;
                redisOpts.ConnectTimeout = 1500;
                redisOpts.SyncTimeout = 1500;
                var multiplexer = ConnectionMultiplexer.Connect(redisOpts);
                services.AddSingleton<IConnectionMultiplexer>(multiplexer);
                Console.WriteLine("[Redis Bootstrap] Initialized non-blocking Redis client.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Redis Bootstrap Notice] {ex.Message}. Using In-Memory Cache.");
            }
        }
        else
        {
            Console.WriteLine("[Redis Bootstrap] Running in Zero-Latency High-Speed In-Memory Cache mode.");
        }
        services.AddSingleton<IRedisCacheService, RedisCacheService>();

        // 4. Application Services (Consistent Singleton / Scoped Lifetimes)
        services.AddSingleton<IEmailService, EmailService>();
        services.AddSingleton<IEmailVerificationService, EmailVerificationService>();
        services.AddScoped<IDownloadHistoryService, SqliteDownloadHistoryService>();
        services.AddSingleton<IAdminSettingsService, AdminSettingsService>();
        services.AddHostedService<CloudSettingsSyncWorker>();
        services.AddSingleton<IDownloadAnalyticsService, MongoDbAnalyticsService>();

        // 5. Playlist Services
        services.AddSingleton<IYouTubePlaylistService, YouTubePlaylistService>();
        services.AddSingleton<IPlaylistQueueManager, PlaylistQueueManager>();

        // 6. Decoupled Core Super-Engines
        services.AddSingleton<Zonix.Core.M3U8Parser>(sp =>
            new Zonix.Core.M3U8Parser(Zonix.Core.StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromSeconds(45))));
        services.AddSingleton<TranscoderEngine>();
        services.AddSingleton<TurboDownloadEngine>();
        services.AddSingleton<MediaAnalyzerEngine>();
        services.AddSingleton<ServiceHealthMonitor>();
        services.AddSingleton<PowerFeaturesEngine>();
        services.AddSingleton<BulkBatchEngine>();
        services.AddSingleton<CookieVaultEngine>();

        // 7. MVC Controllers & Views
        services.AddControllersWithViews()
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
            });

        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
        });

        return services;
    }
}
