using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SaveZonix.Core;
using SaveZonix.Endpoints;
using SaveZonix.Extensions;
using SaveZonix.Models;
using Zonix.Core.Engines;

// 0. Smart Port Hunting & Single-Instance Guard (Dedicated base: 50550)
int basePort = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var envPort) ? envPort : 50550;
int port = basePort;
bool isAlreadyRunning = false;

bool fromExtension = args.Any(a => a.Equals("--from-extension", StringComparison.OrdinalIgnoreCase) 
                                || a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
string? protocolArg = args.FirstOrDefault(a => a.StartsWith("savezonix:", StringComparison.OrdinalIgnoreCase));

using (var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) })
{
    for (int p = basePort; p <= basePort + 9; p++)
    {
        try
        {
            var res = await client.GetAsync($"http://127.0.0.1:{p}/api/system/health");
            if (res.IsSuccessStatusCode)
            {
                port = p;
                isAlreadyRunning = true;
                break;
            }
        }
        catch { }
    }
}

if (isAlreadyRunning)
{
    // If invoked via custom protocol with target URL, open directly to download
    if (!string.IsNullOrEmpty(protocolArg))
    {
        try
        {
            var uri = new Uri(protocolArg);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            if (query.TryGetValue("url", out var targetUrl) && !string.IsNullOrEmpty(targetUrl))
            {
                MediaHelper.OpenBrowser($"http://localhost:{port}/?url={Uri.EscapeDataString(targetUrl!)}&autoDownload=1");
                return;
            }
        }
        catch { }
    }

    // Only open browser if not initiated silently or from extension
    if (!fromExtension && string.IsNullOrEmpty(protocolArg))
    {
        MediaHelper.OpenBrowser($"http://localhost:{port}");
    }
    return;
}

// Find first free port in range
for (int p = basePort; p <= basePort + 9; p++)
{
    try
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, p);
        listener.Start();
        listener.Stop();
        port = p;
        break;
    }
    catch { }
}

CrashGuard.Initialize();

string rootDir = MediaHelper.FindRootWithWwwroot();
string wwwrootDir = Path.Combine(rootDir, "wwwroot");
Directory.SetCurrentDirectory(rootDir);
DotEnvLoader.Load(rootDir);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = rootDir,
    WebRootPath = wwwrootDir
});

// 1. Dependency Injection: Register modular services & engines
builder.Services.AddSaveZonixServices(builder.Configuration);

builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

var app = builder.Build();

// 2. HTTP Pipeline & Middlewares
app.UseSaveZonixMiddlewares();

// 3. Map Modular API Endpoint Slices (Clean, Decoupled & Zero Admin Loopholes)
app.MapDownloadEndpoints();
app.MapAuthEndpoints();
app.MapExtensionEndpoints();
app.MapMediaPowerEndpoints();
app.MapSystemEndpoints();

// 4. Default MVC Controller Route
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// 5. Background Startup Lifecycle (Orphan reconcile & auto-launch browser)
app.Lifetime.ApplicationStarted.Register(() =>
{
    _ = Task.Run(async () =>
    {
        await app.RunStartupTasksAsync();
    });

    _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(250);
            if (!string.IsNullOrEmpty(protocolArg))
            {
                try
                {
                    var uri = new Uri(protocolArg);
                    var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                    if (query.TryGetValue("url", out var targetUrl) && !string.IsNullOrEmpty(targetUrl))
                    {
                        MediaHelper.OpenBrowser($"http://localhost:{port}/?url={Uri.EscapeDataString(targetUrl!)}&autoDownload=1");
                        return;
                    }
                }
                catch { }
            }

            if (!fromExtension && string.IsNullOrEmpty(protocolArg))
            {
                MediaHelper.OpenBrowser($"http://localhost:{port}");
            }
        }
        catch { }
    });
});

Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine($@"
══════════════════════════════════════════════════════════════════
  🚀 SaveZonix Client Engine v2.5.4 Running
  ⚡ Parallel Segment Downloader & Media Studio Online
  🌐 http://localhost:{port}
══════════════════════════════════════════════════════════════════
");
Console.ResetColor();

await app.RunAsync();

// ─────────────────────────────────────────────────────────────
// Backward Compatibility Forwarders for Existing Controllers
// ─────────────────────────────────────────────────────────────
namespace SaveZonix
{
    public partial class Program
    {
        public static HashSet<string> GetActiveTaskIds() =>
            DownloadTaskManager.GetActiveTaskIds().ToHashSet();

        public static void CancelTask(string taskId) =>
            DownloadTaskManager.CancelTask(taskId);

        public static List<DownloadTaskState> GetActiveSingleTasks() =>
            DownloadTaskManager.GetActiveSingleTasks();

        public static ConcurrentDictionary<string, DownloadTaskState> Tasks =>
            DownloadTaskManager.Tasks;
    }
}
