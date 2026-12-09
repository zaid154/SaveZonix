using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Zonix.Core.Engines;

public record CookieVaultStatus(
    bool HasCookies,
    int CookieCount,
    DateTime? LastUpdated,
    bool HasYouTubeSession,
    string Summary
);

/// <summary>
/// Secure Browser Cookie Vault &amp; Session Synchronizer.
/// Thread-safe storage protected at rest under %LocalAppData%/SaveZonix/cookies.dat.
/// </summary>
public class CookieVaultEngine
{
    public static CookieVaultEngine? DefaultInstance { get; private set; }

    private readonly object _lock = new();
    private readonly string _encryptedCookieFilePath;
    private readonly string _legacyPlaintextPath;
    private CookieContainer _cookieContainer = new();
    private bool _hasCookies = false;
    private DateTime? _lastUpdated = null;
    private int _cookieCount = 0;
    private bool _hasYouTubeSession = false;

    public CookieVaultEngine()
    {
        DefaultInstance ??= this;

        string dataDir = Environment.GetEnvironmentVariable("SAVEZONIX_DATA_DIR")
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaveZonix");
        try { Directory.CreateDirectory(dataDir); } catch { }

        _encryptedCookieFilePath = Path.Combine(dataDir, "cookies.dat");
        _legacyPlaintextPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cookies.txt");
        LoadExistingCookies();
    }

    public CookieVaultStatus GetStatus()
    {
        lock (_lock)
        {
            return new CookieVaultStatus(
                HasCookies: _hasCookies,
                CookieCount: _cookieCount,
                LastUpdated: _lastUpdated,
                HasYouTubeSession: _hasYouTubeSession,
                Summary: _hasCookies
                    ? $"Active ({_cookieCount} cookies stored, YouTube session: {(_hasYouTubeSession ? "Authenticated" : "Guest")})"
                    : "No cookies imported. Running in anonymous guest mode."
            );
        }
    }

    public CookieContainer GetContainer()
    {
        lock (_lock)
        {
            return _cookieContainer;
        }
    }

    public string? GetCookieHeaderForUri(Uri? uri)
    {
        if (uri == null) return null;
        lock (_lock)
        {
            if (!_hasCookies) return null;
            try
            {
                var header = _cookieContainer.GetCookieHeader(uri);
                return string.IsNullOrEmpty(header) ? null : header;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Imports Netscape format or JSON format cookies, replacing any prior session cleanly.
    /// </summary>
    public bool ImportCookies(string rawContent) => ImportCookiesInternal(rawContent, persist: true);

    private bool ImportCookiesInternal(string rawContent, bool persist)
    {
        if (string.IsNullOrWhiteSpace(rawContent)) return false;

        lock (_lock)
        {
            try
            {
                var nextContainer = new CookieContainer();
                bool ytFound;
                int count = rawContent.TrimStart().StartsWith('[')
                    ? ParseJsonCookies(rawContent, nextContainer, out ytFound)
                    : ParseNetscapeCookies(rawContent, nextContainer, out ytFound);

                if (count > 0)
                {
                    if (persist)
                    {
                        WriteEncryptedCookieStore(rawContent);
                    }

                    _cookieContainer = nextContainer;
                    _hasCookies = true;
                    _cookieCount = count;
                    _hasYouTubeSession = ytFound;
                    _lastUpdated = DateTime.UtcNow;
                    CrashGuard.LogMessage($"CookieVault: Successfully imported {count} cookies (YouTube auth: {ytFound}).");
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                CrashGuard.LogCrashEvent("CookieVaultEngine.ImportCookies", ex);
                return false;
            }
        }
    }

    public void ClearCookies()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_encryptedCookieFilePath)) File.Delete(_encryptedCookieFilePath);
                if (File.Exists(_legacyPlaintextPath)) File.Delete(_legacyPlaintextPath);
            }
            catch { }

            _cookieContainer = new CookieContainer();
            _hasCookies = false;
            _cookieCount = 0;
            _hasYouTubeSession = false;
            _lastUpdated = null;
            CrashGuard.LogMessage("CookieVault: Cookies cleared.");
        }
    }

    private void LoadExistingCookies()
    {
        try
        {
            if (File.Exists(_encryptedCookieFilePath))
            {
                string? decrypted = ReadEncryptedCookieStore();
                if (!string.IsNullOrWhiteSpace(decrypted))
                {
                    ImportCookiesInternal(decrypted, persist: false);
                }
                return;
            }

            // Migrate legacy plaintext cookies.txt out of BaseDirectory if present
            if (File.Exists(_legacyPlaintextPath))
            {
                string legacy = File.ReadAllText(_legacyPlaintextPath);
                if (ImportCookiesInternal(legacy, persist: true))
                {
                    try { File.Delete(_legacyPlaintextPath); } catch { }
                }
            }
        }
        catch { }
    }

    private byte[] DeriveStorageKey()
    {
        string seed = $"{Environment.MachineName}|{Environment.UserName}|{_encryptedCookieFilePath}|SaveZonixVault_v1";
        return SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    }

    private void WriteEncryptedCookieStore(string rawContent)
    {
        byte[] key = DeriveStorageKey();
        byte[] plaintext = Encoding.UTF8.GetBytes(rawContent);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] ciphertext = new byte[plaintext.Length];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("SZXC1"));
        ms.Write(nonce);
        ms.Write(tag);
        ms.Write(ciphertext);

        string tempPath = _encryptedCookieFilePath + ".tmp";
        File.WriteAllBytes(tempPath, ms.ToArray());
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        File.Move(tempPath, _encryptedCookieFilePath, overwrite: true);
    }

    private string? ReadEncryptedCookieStore()
    {
        byte[] blob = File.ReadAllBytes(_encryptedCookieFilePath);
        if (blob.Length < 5 + 12 + 16) return null;
        if (Encoding.ASCII.GetString(blob, 0, 5) != "SZXC1") return null;

        byte[] key = DeriveStorageKey();
        byte[] nonce = blob.AsSpan(5, 12).ToArray();
        byte[] tag = blob.AsSpan(17, 16).ToArray();
        byte[] ciphertext = blob.AsSpan(33).ToArray();
        byte[] plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }

    private static string SanitizeCookieValue(string value)
    {
        string cleaned = (value ?? string.Empty).Replace("\r", "").Replace("\n", "");
        if ((cleaned.Contains(',') || cleaned.Contains(';')) && !(cleaned.StartsWith('"') && cleaned.EndsWith('"')))
        {
            cleaned = $"\"{cleaned.Replace("\"", "")}\"";
        }
        return cleaned;
    }

    private static string NormalizeCookieDomain(string domain, bool includeSubdomains)
    {
        string trimmed = (domain ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        if (includeSubdomains && !trimmed.StartsWith('.'))
            return "." + trimmed;
        return trimmed;
    }

    private static int ParseNetscapeCookies(string text, CookieContainer targetContainer, out bool ytFound)
    {
        int count = 0;
        ytFound = false;
        var lines = text.Split('\n');

        foreach (var line in lines)
        {
            var l = line.TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(l) || l.TrimStart().StartsWith('#')) continue;

            var parts = l.Split('\t');
            if (parts.Length < 7) continue;

            bool includeSubdomains = parts[1].Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            string domain = NormalizeCookieDomain(parts[0], includeSubdomains);
            string path = string.IsNullOrWhiteSpace(parts[2]) ? "/" : parts[2].Trim();
            string name = parts[5].Trim();
            string value = SanitizeCookieValue(parts[6]);

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(domain)) continue;
            if (domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) ytFound = true;

            try
            {
                var cookie = new Cookie(name, value, path, domain)
                {
                    Secure = parts[3].Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase)
                };
                targetContainer.Add(cookie);
                count++;
            }
            catch { }
        }

        return count;
    }

    private static int ParseJsonCookies(string json, CookieContainer targetContainer, out bool ytFound)
    {
        int count = 0;
        ytFound = false;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    string name = el.TryGetProperty("name", out var n) ? n.GetString()?.Trim() ?? "" : "";
                    string value = el.TryGetProperty("value", out var v) ? SanitizeCookieValue(v.GetString() ?? "") : "";
                    string domain = el.TryGetProperty("domain", out var d) ? (d.GetString() ?? "").Trim() : "";
                    string path = el.TryGetProperty("path", out var p) && !string.IsNullOrWhiteSpace(p.GetString()) ? p.GetString()!.Trim() : "/";

                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(domain))
                    {
                        if (domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) ytFound = true;
                        try
                        {
                            var cookie = new Cookie(name, value, path, domain);
                            targetContainer.Add(cookie);
                            count++;
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }

        return count;
    }
}
