using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SaveZonix.Core;
using SaveZonix.Services;
using StreamHelper.Services;
using Zonix.Core;

namespace SaveZonix.Extensions;

public static class WebApplicationExtensions
{
    public static WebApplication UseSaveZonixMiddlewares(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler(errorApp =>
            {
                errorApp.Run(async context =>
                {
                    if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                    {
                        var feature = context.Features.Get<IExceptionHandlerFeature>();
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsJsonAsync(new
                        {
                            success = false,
                            message = feature?.Error?.Message ?? "An internal server error occurred."
                        });
                        return;
                    }

                    context.Response.Redirect("/Home/Error");
                });
            });
            app.UseHsts();
        }

        // Cache static assets cleanly: only immutable when fingerprinted (?v=)
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                var fileName = ctx.File.Name.ToLowerInvariant();
                if (fileName == "favicon.ico" || fileName == "app.ico" || fileName.EndsWith(".zip", StringComparison.Ordinal))
                {
                    ctx.Context.Response.Headers.CacheControl = "no-cache, must-revalidate";
                }
                else if (ctx.Context.Request.Query.ContainsKey("v"))
                {
                    const int durationInSeconds = 60 * 60 * 24 * 365;
                    ctx.Context.Response.Headers.CacheControl = $"public,max-age={durationInSeconds},immutable";
                }
                else
                {
                    ctx.Context.Response.Headers.CacheControl = "public,max-age=300,must-revalidate";
                }
            }
        });

        app.UseRouting();

        app.UseAuthentication();
        app.UseAuthorization();

        // Reject untrusted cross-origin browser requests to local APIs & WebSockets
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            bool isApiOrHub = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
                              path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);

            if (isApiOrHub && context.Request.Headers.TryGetValue("Origin", out var originHeader))
            {
                bool isPublicImageProxy = path.StartsWithSegments("/api/proxy-image", StringComparison.OrdinalIgnoreCase) ||
                                          path.StartsWithSegments("/api/proxy/thumbnail", StringComparison.OrdinalIgnoreCase);

                if (!isPublicImageProxy && !StreamSecurityHelper.IsTrustedLocalOrigin(originHeader, context.Request.Host.Value))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { success = false, message = "Forbidden cross-origin request." });
                    return;
                }
            }

            await next();
        });

        // Must run AFTER UseAuthentication so context.User.Identity.IsAuthenticated is populated
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
            bool isSensitive = path.StartsWith("/account") ||
                               path.StartsWith("/api/auth") ||
                               path.StartsWith("/api/admin") ||
                               path.StartsWith("/api/user") ||
                               path.StartsWith("/api/cookies") ||
                               path.StartsWith("/api/downloads") ||
                               path.StartsWith("/api/engine") ||
                               context.User.Identity?.IsAuthenticated == true;

            if (isSensitive)
            {
                context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, private, max-age=0";
                context.Response.Headers.Pragma = "no-cache";
                context.Response.Headers.Expires = "0";
            }

            await next();
        });

        app.MapHub<SaveZonix.Hubs.DownloadHub>("/hubs/download");

        return app;
    }

    public static async Task RunStartupTasksAsync(this WebApplication app)
    {
        try
        {
            await SqliteDownloadHistoryService.InitializeDatabaseAsync(app.Services);
            Console.WriteLine("[Startup] SQLite Database (WAL mode) verified & ready.");
        }
        catch (Exception dbEx)
        {
            Console.WriteLine($"[Startup SQLite Notice] {dbEx.Message}");
        }

        try
        {
            using var startupScope = app.Services.CreateScope();
            var startupHistoryService = startupScope.ServiceProvider.GetService<IDownloadHistoryService>();
            var queueManager = startupScope.ServiceProvider.GetService<IPlaylistQueueManager>();

            if (startupHistoryService != null)
            {
                var activeIds = new HashSet<string>(DownloadTaskManager.GetActiveTaskIds(), StringComparer.OrdinalIgnoreCase);
                if (queueManager != null)
                {
                    foreach (var job in queueManager.GetActiveJobs())
                    {
                        if (job.Items == null) continue;
                        foreach (var item in job.Items)
                        {
                            if (!string.IsNullOrEmpty(item.TaskId)) activeIds.Add(item.TaskId);
                        }
                    }
                }

                int cleaned = await startupHistoryService.ReconcileOrphanedDownloadsAsync(activeIds);
                if (cleaned > 0)
                {
                    Console.WriteLine($"[Startup] Reconciled {cleaned} orphaned download(s) to Cancelled.");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Startup Reconciliation Notice] {ex.Message}");
        }
    }
}
