using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using SaveZonix.Core;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Services;
using Zonix.Core;
using Zonix.Core.Engines;

namespace SaveZonix.Endpoints;

public static class SystemEndpoints
{
    private static readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> _clientErrorLimiter = new();

    public static WebApplication MapSystemEndpoints(this WebApplication app)
    {
        // 1. Client Desktop Health Check (Used by Browser Extension & SaveZonixHost)
        app.MapGet("/api/system/health", () =>
        {
            return Results.Ok(new
            {
                status = "running",
                version = AppConstants.AppVersion,
                engine = "SaveZonix Turbo Multi-Threaded Engine",
                port = AppConstants.ActivePort,
                timestamp = DateTime.UtcNow
            });
        });

        // 2. Local Network Info (Reports real bound port & only advertises LAN URLs when LAN binding is active)
        app.MapGet("/api/system/network-info", (IServer server) =>
        {
            int actualPort = ResolveBoundPort(server);
            var ips = new List<string>();
            if (AppConstants.LanEnabled)
            {
                try
                {
                    var host = Dns.GetHostEntry(Dns.GetHostName());
                    foreach (var ip in host.AddressList)
                    {
                        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        {
                            ips.Add(ip.ToString());
                        }
                    }
                }
                catch { }
            }

            var urls = ips.Select(ip => $"http://{ip}:{actualPort}").ToList();

            return Results.Ok(new
            {
                success = true,
                lanEnabled = AppConstants.LanEnabled,
                port = actualPort.ToString(),
                localIps = ips,
                fullUrls = urls
            });
        });

        // 3. Silent Auto-Updater APIs (Official GitHub Releases only + Local Origin Guard)
        app.MapPost("/api/system/silent-update", (HttpContext ctx, SilentUpdateRequest req) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (!SilentUpdateManager.IsAllowedUpdateUrl(req?.DownloadUrl, out var urlError))
                return Results.BadRequest(new { success = false, message = urlError ?? "Invalid download URL." });

            if (!SilentUpdateManager.TryValidateTargetVersion(req?.TargetVersion, out _, out var verError))
                return Results.BadRequest(new { success = false, message = verError ?? "Invalid target version." });

            bool started = SilentUpdateManager.StartUpdate(req!.DownloadUrl, req.TargetVersion, req.Sha256);
            var snap = SilentUpdateManager.GetSnapshot();
            if (!started)
            {
                string msg = snap.IsError ? snap.ErrorMessage : "Update already running.";
                return snap.IsError
                    ? Results.BadRequest(new { success = false, message = msg })
                    : Results.Ok(new { success = false, message = msg });
            }

            return Results.Ok(new { success = true, message = "Update download initialized." });
        });

        app.MapGet("/api/system/update-progress", () =>
        {
            var state = SilentUpdateManager.GetSnapshot();
            return Results.Ok(new
            {
                isActive = state.IsActive,
                targetVersion = state.TargetVersion,
                percent = state.Percent,
                downloadedBytes = state.DownloadedBytes,
                totalBytes = state.TotalBytes,
                downloadedMB = Math.Round((double)state.DownloadedBytes / (1024 * 1024), 1),
                totalMB = Math.Round((double)state.TotalBytes / (1024 * 1024), 1),
                status = state.Status,
                isComplete = state.IsComplete,
                isError = state.IsError,
                errorMessage = state.ErrorMessage
            });
        });

        // 4. Remote App Configuration
        app.MapGet("/api/app-config", async (IAdminSettingsService adminSettings) =>
        {
            var settings = await adminSettings.GetAllSettingsAsync();
            var dlUrl = settings.GetValueOrDefault(
                "DownloadUrl",
                $"https://github.com/zaid154/SaveZonix/releases/download/v{AppConstants.AppVersion}/SaveZonix-Setup-v{AppConstants.AppVersion}.exe");

            return Results.Ok(new
            {
                latestAppVersion = settings.GetValueOrDefault("LatestAppVersion", AppConstants.AppVersion),
                minAllowedVersion = settings.GetValueOrDefault("MinAllowedVersion", "2.0.0"),
                forceUpdate = settings.GetValueOrDefault("ForceUpdate", "false").Equals("true", StringComparison.OrdinalIgnoreCase),
                downloadUrl = dlUrl,
                appDownloadUrl = dlUrl,
                updateChangelog = settings.GetValueOrDefault("UpdateChangelog", "Parallel multi-threaded downloads, 4K Cinema Player & stability fixes."),
                silentAutoUpdate = settings.GetValueOrDefault("SilentAutoUpdate", "true").Equals("true", StringComparison.OrdinalIgnoreCase),
                freeDailyLimit = int.TryParse(settings.GetValueOrDefault("FreeDailyDownloadLimit", "10"), out var limit) ? limit : 10,
                lock4KForVip = settings.GetValueOrDefault("Lock4KForVIP", "false").Equals("true", StringComparison.OrdinalIgnoreCase),
                announcementMessage = settings.GetValueOrDefault("AnnouncementMessage", "")
            });
        });

        // 5. Client-Side Crash & Error Diagnostics Logging (Rate-limited & Size-bounded)
        app.MapPost("/api/analytics/client-error", async (ErrorDiagnosticLog errorLog, IDownloadAnalyticsService analytics, HttpContext ctx) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            if (!AllowClientErrorLog(ip))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);

            errorLog.ClientIp = ip;
            errorLog.UserAgent = Truncate(ctx.Request.Headers.UserAgent.ToString(), 256);
            errorLog.Url = Truncate(errorLog.Url, 1024);
            errorLog.ErrorType = Truncate(errorLog.ErrorType, 64);
            errorLog.ErrorMessage = Truncate(errorLog.ErrorMessage, 2000);
            errorLog.StackTrace = Truncate(errorLog.StackTrace, 4000);
            errorLog.Timestamp = DateTime.UtcNow;

            await analytics.LogErrorDiagnosticAsync(errorLog);
            return Results.Ok(new { success = true });
        });

        // 6. Local Engine Health Telemetry (Protected from cross-origin unauthenticated scraping)
        app.MapGet("/api/engine/health", (HttpContext ctx, ServiceHealthMonitor monitor) =>
        {
            if (!CanReadLocalTelemetry(ctx)) return Results.Unauthorized();
            return Results.Ok(monitor.GetHealthSnapshot());
        });

        app.MapGet("/api/engine/stats", (HttpContext ctx, ServiceHealthMonitor monitor) =>
        {
            if (!CanReadLocalTelemetry(ctx)) return Results.Unauthorized();
            return Results.Ok(monitor.GetHealthSnapshot());
        });

        return app;
    }

    private static bool CanReadLocalTelemetry(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated == true) return true;
        var remote = ctx.Connection.RemoteIpAddress;
        bool isLoopback = remote == null || IPAddress.IsLoopback(remote);
        return isLoopback && StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value);
    }

    private static int ResolveBoundPort(IServer server)
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses != null)
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr.Replace("://*", "://localhost").Replace("://+", "://localhost"), UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    return uri.Port;
                }
            }
        }
        return AppConstants.ActivePort;
    }

    private static bool AllowClientErrorLog(string ip)
    {
        DateTime now = DateTime.UtcNow;
        if (_clientErrorLimiter.Count > 2048)
        {
            foreach (var k in _clientErrorLimiter.Keys.ToList())
            {
                if (_clientErrorLimiter.TryGetValue(k, out var existing) && (now - existing.WindowStart).TotalMinutes >= 1)
                    _clientErrorLimiter.TryRemove(k, out _);
            }
        }

        var entry = _clientErrorLimiter.AddOrUpdate(
            ip,
            _ => (1, now),
            (_, prev) => (now - prev.WindowStart).TotalMinutes >= 1 ? (1, now) : (prev.Count + 1, prev.WindowStart));

        return entry.Count <= 20;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= maxLen ? value : value[..maxLen];
    }
}
