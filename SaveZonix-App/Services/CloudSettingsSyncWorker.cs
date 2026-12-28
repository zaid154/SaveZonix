using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SaveZonix.Core;
using StreamHelper.Services;

namespace SaveZonix.Services;

public class CloudSettingsSyncWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CloudSettingsSyncWorker> _logger;
    private readonly string _cloudConfigUrl;
    private string? _lastAttemptedUpdateVersion;
    private static readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public CloudSettingsSyncWorker(
        IServiceProvider serviceProvider,
        ILogger<CloudSettingsSyncWorker> logger,
        IConfiguration? config = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        string baseUrl = config?["CloudApi:BaseUrl"]?.TrimEnd('/') ?? "https://savezonix.onrender.com";
        _cloudConfigUrl = $"{baseUrl}/api/app-config";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[CloudSyncWorker] Starting periodic Cloud Configuration sync ({Url})...", _cloudConfigUrl);

        await Task.Delay(5000, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var response = await _httpClient.GetAsync(_cloudConfigUrl, stoppingToken);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(stoppingToken);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var adminSettings = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
                        var existing = await adminSettings.GetAllSettingsAsync();
                        var updates = BuildChangedSettings(root, existing);

                        if (updates.Count > 0)
                        {
                            await adminSettings.UpdateSettingsAsync(updates);
                        }

                        TryTriggerSilentAutoUpdate(root);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("[CloudSyncWorker] Notice: {Message}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    internal static Dictionary<string, string> BuildChangedSettings(JsonElement root, IReadOnlyDictionary<string, string>? current)
    {
        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (TryGetString(root, "latestAppVersion", out var lv))
            desired["LatestAppVersion"] = lv;
        if (TryGetString(root, "minAllowedVersion", out var mv))
            desired["MinAllowedVersion"] = mv;
        if (TryGetBool(root, "forceUpdate", out var fu))
            desired["ForceUpdate"] = fu ? "true" : "false";
        if (TryGetString(root, "appDownloadUrl", out var du))
            desired["DownloadUrl"] = du;
        if (TryGetInt(root, "freeDailyLimit", out var fdl))
            desired["FreeDailyDownloadLimit"] = fdl.ToString();
        if (TryGetBool(root, "lock4KForVip", out var l4k))
            desired["Lock4KForVIP"] = l4k ? "true" : "false";
        if (TryGetString(root, "announcementMessage", out var am, allowEmpty: true))
            desired["AnnouncementMessage"] = am;
        if (TryGetBool(root, "registrationEnabled", out var reg))
            desired["RegistrationEnabled"] = reg ? "true" : "false";
        if (TryGetBool(root, "emailVerificationRequired", out var evr))
            desired["EmailVerificationRequired"] = evr ? "true" : "false";
        if (TryGetBool(root, "maintenanceMode", out var mm))
            desired["MaintenanceMode"] = mm ? "true" : "false";
        if (TryGetInt(root, "defaultThreads", out var dt) && dt >= 1)
            desired["DefaultThreads"] = Math.Clamp(dt, 1, 256).ToString();
        if (TryGetInt(root, "maxThreads", out var mt) && mt >= 1)
            desired["MaxThreads"] = Math.Clamp(mt, 1, 256).ToString();
        if (TryGetInt(root, "strictCdnMaxThreads", out var st) && st >= 1)
            desired["StrictCdnMaxThreads"] = Math.Clamp(st, 1, 128).ToString();

        var delta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in desired)
        {
            if (current == null || !current.TryGetValue(kv.Key, out var prev) || !string.Equals(prev, kv.Value, StringComparison.Ordinal))
            {
                delta[kv.Key] = kv.Value;
            }
        }
        return delta;
    }

    private void TryTriggerSilentAutoUpdate(JsonElement root)
    {
        try
        {
            bool silentEnabled = !TryGetBool(root, "silentAutoUpdate", out var sau) || sau;
            if (!silentEnabled) return;

            if (!TryGetString(root, "latestAppVersion", out var latestVer)) return;
            if (!TryGetString(root, "appDownloadUrl", out var dlUrl)) return;
            TryGetString(root, "appSha256", out var sha256);

            if (!SilentUpdateManager.TryValidateTargetVersion(latestVer, out var cleanVer, out _)) return;
            if (string.Equals(_lastAttemptedUpdateVersion, cleanVer, StringComparison.OrdinalIgnoreCase)) return;
            if (!SilentUpdateManager.IsAllowedUpdateUrl(dlUrl, out _)) return;

            var snap = SilentUpdateManager.GetSnapshot();
            if (snap.IsActive) return;

            if (DownloadTaskManager.GetActiveSingleTasks().Count > 0)
            {
                _logger.LogDebug("[CloudSyncWorker] Deferring silent update to v{Version} while download is active.", cleanVer);
                return;
            }

            _lastAttemptedUpdateVersion = cleanVer;
            _logger.LogInformation("[CloudSyncWorker] Triggering zero-touch silent update to v{Version}...", cleanVer);
            SilentUpdateManager.StartUpdate(dlUrl, cleanVer, string.IsNullOrWhiteSpace(sha256) ? null : sha256);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[CloudSyncWorker] Auto-update check skipped: {Message}", ex.Message);
        }
    }

    private static bool TryGetString(JsonElement root, string prop, out string value, bool allowEmpty = false)
    {
        value = string.Empty;
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String) return false;
        var s = el.GetString();
        if (!allowEmpty && string.IsNullOrWhiteSpace(s)) return false;
        value = s ?? string.Empty;
        return true;
    }

    private static bool TryGetBool(JsonElement root, string prop, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var b)) { value = b; return true; }
        return false;
    }

    private static bool TryGetInt(JsonElement root, string prop, out int value)
    {
        value = 0;
        if (!root.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value)) return true;
        return false;
    }
}
