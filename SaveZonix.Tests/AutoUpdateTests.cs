using System.Collections.Generic;
using System.Text.Json;
using SaveZonix.Core;
using SaveZonix.Services;
using Xunit;

namespace SaveZonix.Tests;

public class AutoUpdateTests
{
    [Fact]
    public void IsAllowedUpdateUrl_AllowsOfficialGitHubReleaseHttpsOnly()
    {
        Assert.True(SilentUpdateManager.IsAllowedUpdateUrl(
            "https://github.com/zaid154/SaveZonix/releases/download/v2.5.5/SaveZonix-Setup-v2.5.5.exe",
            out _));

        Assert.False(SilentUpdateManager.IsAllowedUpdateUrl(
            "http://github.com/zaid154/SaveZonix/releases/download/v2.5.5/SaveZonix-Setup-v2.5.5.exe",
            out _));

        Assert.False(SilentUpdateManager.IsAllowedUpdateUrl(
            "https://evil.example.com/SaveZonix-Setup.exe",
            out _));

        Assert.False(SilentUpdateManager.IsAllowedUpdateUrl(
            "https://127.0.0.1/SaveZonix-Setup.exe",
            out _));
    }

    [Fact]
    public void TryValidateTargetVersion_AcceptsOnlyNewerStrictSemver()
    {
        Assert.True(SilentUpdateManager.TryValidateTargetVersion("99.0.0", out var clean, out _));
        Assert.Equal("99.0.0", clean);

        Assert.False(SilentUpdateManager.TryValidateTargetVersion(AppConstants.AppVersion, out _, out _));
        Assert.False(SilentUpdateManager.TryValidateTargetVersion("1.0.0", out _, out _));
        Assert.False(SilentUpdateManager.TryValidateTargetVersion("2.5.5-beta", out _, out _));
    }

    [Fact]
    public void BuildChangedSettings_DetectsNewVersionAndDownloadUrl()
    {
        using var doc = JsonDocument.Parse("""
            {
              "latestAppVersion": "2.6.0",
              "appDownloadUrl": "https://github.com/zaid154/SaveZonix/releases/download/v2.6.0/SaveZonix-Setup-v2.6.0.exe",
              "silentAutoUpdate": true
            }
            """);

        var current = new Dictionary<string, string>
        {
            ["LatestAppVersion"] = "2.5.4",
            ["DownloadUrl"] = "https://github.com/zaid154/SaveZonix/releases"
        };

        var delta = CloudSettingsSyncWorker.BuildChangedSettings(doc.RootElement, current);

        Assert.Equal("2.6.0", delta["LatestAppVersion"]);
        Assert.Equal("https://github.com/zaid154/SaveZonix/releases/download/v2.6.0/SaveZonix-Setup-v2.6.0.exe", delta["DownloadUrl"]);
    }
}
