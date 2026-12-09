using System;
using System.Reflection;

namespace SaveZonix.Core;

/// <summary>
/// Central application metadata, version info, and trusted update host configuration.
/// </summary>
public static class AppConstants
{
    public const string AppVersion = "2.5.4";

    public const int DefaultBasePort = 50550;
    public const int PortHuntRange = 10;

    /// <summary>
    /// Actual Kestrel bound port resolved at runtime.
    /// </summary>
    public static int ActivePort { get; set; } = DefaultBasePort;

    /// <summary>
    /// Whether non-loopback LAN binding was explicitly enabled.
    /// </summary>
    public static bool LanEnabled { get; set; } = false;

    /// <summary>
    /// Trusted HTTPS URL prefixes permitted for Silent Auto-Updater downloads.
    /// </summary>
    public static readonly string[] AllowedUpdateUrlPrefixes =
    {
        "https://github.com/zaid154/SaveZonix/releases/download/",
        "https://objects.githubusercontent.com/",
        "https://release-assets.githubusercontent.com/"
    };

    public static Version CurrentParsedVersion =>
        Version.TryParse(AppVersion, out var v) ? v : new Version(2, 5, 4);

    public static string GetDisplayVersion()
    {
        var infoVer = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(infoVer)) return AppVersion;
        int plusIdx = infoVer.IndexOf('+');
        return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
    }
}
