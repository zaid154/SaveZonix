using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SaveZonix.Core;
using SaveZonix.Data;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Data;
using StreamHelper.Services;
using Zonix.Core;

namespace SaveZonix.Endpoints;

public static class AuthEndpoints
{
    private static readonly HttpClient _cloudAuthHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static WebApplication MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/send-registration-otp", async (
            HttpContext ctx,
            RegisterRequest req,
            IDownloadAnalyticsService analytics,
            IAdminSettingsService adminSettings,
            IEmailVerificationService verificationService,
            IEmailService emailService,
            IServiceScopeFactory scopeFactory) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            bool regEnabled = await adminSettings.GetSettingBoolAsync("RegistrationEnabled", true);
            if (!regEnabled)
                return Results.BadRequest(new { success = false, message = "New user registrations are currently disabled by administrator." });

            if (req == null || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 6)
                return Results.BadRequest(new { success = false, message = "Please provide a valid email and a password (min 6 characters)." });

            var email = req.Email.Trim().ToLowerInvariant();
            if (verificationService.IsDisposableEmail(email))
            {
                return Results.BadRequest(new
                {
                    success = false,
                    message = "Temporary or disposable email addresses are not supported. Please use a personal email."
                });
            }

            if (await UserExistsAsync(email, analytics, scopeFactory))
            {
                return Results.BadRequest(new { success = false, message = "An account with this email already exists. Please sign in instead." });
            }

            string fullName = string.IsNullOrWhiteSpace(req.FullName) ? email.Split('@')[0] : req.FullName.Trim();
            var otp = verificationService.GenerateAndStoreOtp(email, fullName, req.Password);

            try
            {
                await emailService.SendOtpVerificationEmailAsync(email, otp, fullName);
            }
            catch (Exception ex)
            {
                return Results.Problem($"Unable to send verification email: {ex.Message}", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(new
            {
                success = true,
                message = $"A 6-digit confirmation code was sent to {email}",
                email
            });
        });

        app.MapPost("/api/auth/verify-registration-otp", async (
            HttpContext ctx,
            VerifyOtpRequest req,
            IDownloadAnalyticsService analytics,
            IAdminSettingsService adminSettings,
            IEmailVerificationService verificationService,
            IEmailService emailService,
            IServiceScopeFactory scopeFactory) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            bool regEnabled = await adminSettings.GetSettingBoolAsync("RegistrationEnabled", true);
            if (!regEnabled)
                return Results.BadRequest(new { success = false, message = "Registrations are currently disabled." });

            if (req == null || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Otp))
                return Results.BadRequest(new { success = false, message = "Please enter the 6-digit code sent to your email." });

            var (isValid, error, pendingData) = verificationService.VerifyOtp(req.Email, req.Otp);
            if (!isValid || pendingData == null)
                return Results.BadRequest(new { success = false, message = error ?? "Invalid verification code." });

            var user = new SaveZonixUser
            {
                Id = Guid.NewGuid().ToString("N"),
                FullName = pendingData.FullName,
                Email = pendingData.Email,
                PasswordHash = pendingData.PasswordHash,
                Role = "User",
                AuthProvider = "Local",
                IsActive = true,
                IsVip = false
            };

            await UpsertLocalSqliteUserAsync(scopeFactory, user, emailConfirmed: true);
            await analytics.CreateOrUpdateUserAsync(user);

            await SignInUserClaimsAsync(ctx, user, rememberMe: true);

            _ = Task.Run(async () =>
            {
                try { await emailService.SendWelcomeEmailAsync(user.Email, user.FullName); } catch { }
            });

            return Results.Ok(new
            {
                success = true,
                user = new { user.Id, user.FullName, user.Email, user.Role, user.IsVip }
            });
        });

        app.MapPost("/api/auth/resend-registration-otp", async (
            HttpContext ctx,
            ResendOtpRequest req,
            IEmailVerificationService verificationService,
            IEmailService emailService) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (req == null || string.IsNullOrWhiteSpace(req.Email))
                return Results.BadRequest(new { success = false, message = "Email is required." });

            var (allowed, newOtp, fullName, error) = verificationService.RegenerateAndStoreOtp(req.Email);
            if (!allowed || string.IsNullOrEmpty(newOtp))
                return Results.BadRequest(new { success = false, message = error ?? "Please wait before requesting another code." });

            try
            {
                await emailService.SendOtpVerificationEmailAsync(req.Email.Trim().ToLowerInvariant(), newOtp, fullName ?? "User");
            }
            catch (Exception ex)
            {
                return Results.Problem($"Unable to dispatch verification code: {ex.Message}", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(new { success = true, message = "A new verification code has been sent to your email." });
        });

        app.MapPost("/api/auth/login", async (
            HttpContext ctx,
            LoginRequest req,
            IDownloadAnalyticsService analytics,
            IServiceScopeFactory scopeFactory) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (req == null || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new { success = false, message = "Email and password are required." });

            string cleanEmail = req.Email.Trim().ToLowerInvariant();
            SaveZonixUser? user = await analytics.FindUserByEmailAsync(cleanEmail)
                                  ?? await FindLocalSqliteUserAsync(scopeFactory, cleanEmail);

            if (user == null || string.IsNullOrEmpty(user.PasswordHash) || !MediaHelper.VerifyPassword(req.Password, user.PasswordHash))
            {
                var cloudUrls = new[]
                {
                    "https://savezonix-pro.vercel.app/api/auth/login",
                    "https://savezonix.onrender.com/api/auth/login"
                };
                var payload = System.Text.Json.JsonSerializer.Serialize(new { email = cleanEmail, password = req.Password });
                bool cloudSuccess = false;

                foreach (var url in cloudUrls)
                {
                    try
                    {
                        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                        using var resp = await _cloudAuthHttp.PostAsync(url, content);
                        var json = await resp.Content.ReadAsStringAsync();
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        var root = doc.RootElement;

                        if (resp.IsSuccessStatusCode && root.TryGetProperty("success", out var s) && s.GetBoolean() && root.TryGetProperty("user", out var u))
                        {
                            string? rawId = u.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                            string id = string.IsNullOrWhiteSpace(rawId) ? Guid.NewGuid().ToString("N") : rawId.Trim();
                            string name = u.TryGetProperty("name", out var nProp) ? nProp.GetString() ?? cleanEmail.Split('@')[0] : cleanEmail.Split('@')[0];
                            string uEmail = (u.TryGetProperty("email", out var eProp) ? eProp.GetString() ?? cleanEmail : cleanEmail).Trim().ToLowerInvariant();
                            string role = u.TryGetProperty("role", out var rProp) ? rProp.GetString() ?? "User" : "User";
                            bool isVipCloud = u.TryGetProperty("isVip", out var vProp) && vProp.GetBoolean();
                            DateTime? vipExpCloud = null;
                            if (u.TryGetProperty("vipExpiresAt", out var veProp) && veProp.ValueKind == System.Text.Json.JsonValueKind.String && DateTime.TryParse(veProp.GetString(), out var parsedExp))
                            {
                                vipExpCloud = parsedExp.ToUniversalTime();
                            }

                            user = new SaveZonixUser
                            {
                                Id = id,
                                FullName = name,
                                Email = uEmail,
                                Role = role,
                                IsVip = isVipCloud,
                                VipExpiresAt = vipExpCloud,
                                IsActive = true,
                                PasswordHash = MediaHelper.HashPassword(req.Password)
                            };
                            await UpsertLocalSqliteUserAsync(scopeFactory, user, emailConfirmed: true);
                            await analytics.CreateOrUpdateUserAsync(user);
                            cloudSuccess = true;
                            break;
                        }
                    }
                    catch { }
                }

                if (!cloudSuccess || user == null)
                {
                    return Results.BadRequest(new { success = false, message = "Invalid email or password." });
                }
            }

            if (!user.IsActive)
            {
                return Results.Json(new { success = false, message = "Your account has been deactivated. Please contact support." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(user.Id))
                user.Id = Guid.NewGuid().ToString("N");

            bool isAdmin = string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase);
            bool hasActiveVip = isAdmin || (user.IsVip && (user.VipExpiresAt == null || user.VipExpiresAt >= DateTime.UtcNow));

            user.IsVip = hasActiveVip;
            await SignInUserClaimsAsync(ctx, user, req.RememberMe);

            return Results.Ok(new
            {
                success = true,
                user = new
                {
                    user.Id,
                    user.FullName,
                    user.Email,
                    Role = isAdmin ? "Admin" : user.Role,
                    IsVip = hasActiveVip
                }
            });
        });

        app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { success = true });
        });

        app.MapGet("/api/auth/me", async (HttpContext ctx, IDownloadAnalyticsService analytics) =>
        {
            string clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            int remaining = await analytics.GetGuestRemainingDownloadsAsync(clientIp);
            var settings = await analytics.GetSettingsAsync();

            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                var email = ctx.User.FindFirstValue(ClaimTypes.Email) ?? "";
                var user = await analytics.FindUserByEmailAsync(email);
                bool isAdmin = ctx.User.IsInRole("Admin") || string.Equals(user?.Role, "Admin", StringComparison.OrdinalIgnoreCase);
                bool isVip = isAdmin || (user != null && user.IsVip && (user.VipExpiresAt == null || user.VipExpiresAt >= DateTime.UtcNow));

                return Results.Ok(new
                {
                    isAuthenticated = true,
                    user = new
                    {
                        id = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "",
                        name = ctx.User.Identity.Name,
                        email,
                        role = isAdmin ? "Admin" : (ctx.User.FindFirstValue(ClaimTypes.Role) ?? "User"),
                        isVip,
                        totalDownloads = user?.TotalDownloadsCount ?? 0
                    },
                    guestRemaining = remaining,
                    settings = new { settings.AllowGuestDownloads, settings.GuestDailyDownloadLimit }
                });
            }

            return Results.Ok(new
            {
                isAuthenticated = false,
                guestRemaining = remaining,
                settings = new { settings.AllowGuestDownloads, settings.GuestDailyDownloadLimit }
            });
        });

        app.MapGet("/api/auth/history", async (HttpContext ctx, IDownloadHistoryService historyService) =>
        {
            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();

            var userId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            if (string.IsNullOrWhiteSpace(userId))
                return Results.Ok(Array.Empty<DownloadHistory>());

            var (items, _) = await historyService.GetUserDownloadsAsync(userId, 1, 200, null, null, null);
            return Results.Ok(items);
        });

        return app;
    }

    private static async Task<bool> UserExistsAsync(string cleanEmail, IDownloadAnalyticsService analytics, IServiceScopeFactory scopeFactory)
    {
        if (await analytics.FindUserByEmailAsync(cleanEmail) != null) return true;
        return await FindLocalSqliteUserAsync(scopeFactory, cleanEmail) != null;
    }

    public static async Task<SaveZonixUser?> FindLocalSqliteUserAsync(IServiceScopeFactory scopeFactory, string email)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            string norm = email.Trim().ToLowerInvariant();
            var local = await db.LocalUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Email == norm);
            if (local == null) return null;

            return new SaveZonixUser
            {
                Id = local.Id,
                FullName = local.FullName,
                Email = local.Email,
                PasswordHash = local.PasswordHash,
                Role = local.Role,
                AuthProvider = local.AuthProvider,
                IsVip = local.IsVip,
                VipPlan = local.VipPlan,
                VipExpiresAt = local.VipExpiresAt,
                IsActive = local.IsActive,
                CreatedAt = local.CreatedAt
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task UpsertLocalSqliteUserAsync(
        IServiceScopeFactory scopeFactory,
        SaveZonixUser user,
        bool emailConfirmed = true,
        string? verificationTokenHash = null,
        DateTime? verificationExpiresAt = null)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            string norm = user.Email.Trim().ToLowerInvariant();
            var existing = await db.LocalUsers.FirstOrDefaultAsync(u => u.Email == norm);
            if (existing == null)
            {
                db.LocalUsers.Add(new LocalUser
                {
                    Id = string.IsNullOrWhiteSpace(user.Id) ? Guid.NewGuid().ToString("N") : user.Id,
                    FullName = user.FullName,
                    Email = norm,
                    PasswordHash = user.PasswordHash,
                    Role = string.IsNullOrWhiteSpace(user.Role) ? "User" : user.Role,
                    AuthProvider = string.IsNullOrWhiteSpace(user.AuthProvider) ? "Local" : user.AuthProvider,
                    IsVip = user.IsVip,
                    VipPlan = string.IsNullOrWhiteSpace(user.VipPlan) ? "free" : user.VipPlan,
                    VipExpiresAt = user.VipExpiresAt,
                    IsActive = user.IsActive,
                    EmailConfirmed = emailConfirmed,
                    EmailVerificationTokenHash = verificationTokenHash,
                    EmailVerificationExpiresAt = verificationExpiresAt,
                    LastLoginAt = DateTime.UtcNow,
                    CreatedAt = user.CreatedAt == default ? DateTime.UtcNow : user.CreatedAt,
                    UpdatedAt = DateTime.UtcNow
                });
            }
            else
            {
                existing.FullName = string.IsNullOrWhiteSpace(user.FullName) ? existing.FullName : user.FullName;
                if (!string.IsNullOrWhiteSpace(user.PasswordHash)) existing.PasswordHash = user.PasswordHash;
                if (!string.IsNullOrWhiteSpace(user.Role)) existing.Role = user.Role;
                existing.IsVip = user.IsVip;
                existing.VipPlan = string.IsNullOrWhiteSpace(user.VipPlan) ? existing.VipPlan : user.VipPlan;
                existing.VipExpiresAt = user.VipExpiresAt;
                existing.IsActive = user.IsActive;
                existing.EmailConfirmed = emailConfirmed;
                if (verificationTokenHash != null) existing.EmailVerificationTokenHash = verificationTokenHash;
                if (verificationExpiresAt != null) existing.EmailVerificationExpiresAt = verificationExpiresAt;
                existing.LastLoginAt = DateTime.UtcNow;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync();
        }
        catch { }
    }

    private static async Task SignInUserClaimsAsync(HttpContext ctx, SaveZonixUser user, bool rememberMe)
    {
        bool isAdmin = string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase);
        bool activeVip = isAdmin || (user.IsVip && (user.VipExpiresAt == null || user.VipExpiresAt >= DateTime.UtcNow));

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, string.IsNullOrWhiteSpace(user.Id) ? Guid.NewGuid().ToString("N") : user.Id),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(user.FullName) ? user.Email.Split('@')[0] : user.FullName),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Role, isAdmin ? "Admin" : (string.IsNullOrWhiteSpace(user.Role) ? "User" : user.Role)),
            new("isVip", activeVip ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = rememberMe });
    }
}
