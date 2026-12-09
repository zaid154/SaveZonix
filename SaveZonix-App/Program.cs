using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using SaveZonix.Core;
using SaveZonix.Endpoints;
using SaveZonix.Extensions;
using Zonix.Core;
using Zonix.Core.Engines;

string rootDir = MediaHelper.FindRootWithWwwroot();
string wwwrootDir = Path.Combine(rootDir, "wwwroot");
Directory.SetCurrentDirectory(rootDir);
bool inContainer = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
bool isTesting = string.Equals(Environment.GetEnvironmentVariable("SAVEZONIX_TESTING"), "true", StringComparison.OrdinalIgnoreCase);
bool allowLan = string.Equals(Environment.GetEnvironmentVariable("SAVEZONIX_ALLOW_LAN"), "true", StringComparison.OrdinalIgnoreCase);
if (!isTesting)
{
    DotEnvLoader.Load(rootDir);
}

int basePort = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var envPort) && envPort is >= 1 and <= 65535
    ? envPort
    : AppConstants.DefaultBasePort;
int port = basePort;
bool isAlreadyRunning = false;
bool fromExtension = args.Any(a => a.Equals("--from-extension", StringComparison.OrdinalIgnoreCase)
                                || a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
string? protocolArg = args.FirstOrDefault(a => a.StartsWith("savezonix:", StringComparison.OrdinalIgnoreCase));

if (!inContainer && !isTesting)
{
    using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) };
    for (int p = basePort; p <= Math.Min(65535, basePort + AppConstants.PortHuntRange - 1); p++)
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
    string? launchUrl = ResolveSafeProtocolRedirect(protocolArg, port);
    if (!string.IsNullOrEmpty(launchUrl))
    {
        MediaHelper.OpenBrowser(launchUrl);
        return;
    }

    if (!fromExtension)
    {
        MediaHelper.OpenBrowser($"http://localhost:{port}");
    }
    return;
}

if (!inContainer)
{
    bool foundFreePort = false;
    for (int p = basePort; p <= Math.Min(65535, basePort + AppConstants.PortHuntRange - 1); p++)
    {
        try
        {
            using var listener = new TcpListener(allowLan ? IPAddress.Any : IPAddress.Loopback, p);
            listener.Start();
            listener.Stop();
            port = p;
            foundFreePort = true;
            break;
        }
        catch { }
    }

    if (!foundFreePort)
    {
        try
        {
            using var ephemeral = new TcpListener(allowLan ? IPAddress.Any : IPAddress.Loopback, 0);
            ephemeral.Start();
            port = ((IPEndPoint)ephemeral.LocalEndpoint).Port;
            ephemeral.Stop();
        }
        catch { }
    }
}

AppConstants.ActivePort = port;
AppConstants.LanEnabled = allowLan || inContainer;

CrashGuard.Initialize();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = rootDir,
    WebRootPath = wwwrootDir
});

builder.Services.AddSaveZonixServices(builder.Configuration);

string? configuredUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (!string.IsNullOrWhiteSpace(configuredUrls))
{
    builder.WebHost.UseUrls(configuredUrls);
}
else
{
    string bindHost = (inContainer || allowLan) ? "0.0.0.0" : "127.0.0.1";
    builder.WebHost.UseUrls($"http://{bindHost}:{port}");
}

var app = builder.Build();

await app.RunStartupTasksAsync();

app.UseSaveZonixMiddlewares();

app.MapDownloadEndpoints();
app.MapAuthEndpoints();
app.MapExtensionEndpoints();
app.MapMediaPowerEndpoints();
app.MapSystemEndpoints();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

if (!inContainer && !isTesting)
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250);
                string? launchUrl = ResolveSafeProtocolRedirect(protocolArg, port);
                if (!string.IsNullOrEmpty(launchUrl))
                {
                    MediaHelper.OpenBrowser(launchUrl);
                    return;
                }

                if (!fromExtension && string.IsNullOrEmpty(protocolArg))
                {
                    MediaHelper.OpenBrowser($"http://localhost:{port}");
                }
            }
            catch { }
        });
    });
}

Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine($@"
══════════════════════════════════════════════════════════════════
  SaveZonix Client Engine v{AppConstants.AppVersion} Running
  Parallel Segment Downloader & Media Studio Online
  http://localhost:{port} {(AppConstants.LanEnabled ? "(LAN Enabled)" : "(Localhost)")}
══════════════════════════════════════════════════════════════════
");
Console.ResetColor();

await app.RunAsync();

static string? ResolveSafeProtocolRedirect(string? rawProtocolArg, int activePort)
{
    if (string.IsNullOrWhiteSpace(rawProtocolArg)) return null;
    try
    {
        if (!Uri.TryCreate(rawProtocolArg, UriKind.Absolute, out var uri)) return $"http://localhost:{activePort}";
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        if (query.TryGetValue("url", out var targetUrl) && !string.IsNullOrWhiteSpace(targetUrl))
        {
            string trimmed = targetUrl.ToString().Trim();
            if (StreamSecurityHelper.IsSafePublicDownloadUrl(trimmed, out _, allowBareYouTubeId: true))
            {
                // Require explicit user interaction in UI (never drive-by autoDownload=1)
                return $"http://localhost:{activePort}/?url={Uri.EscapeDataString(trimmed)}";
            }
        }
    }
    catch { }
    return $"http://localhost:{activePort}";
}

public partial class Program { }
