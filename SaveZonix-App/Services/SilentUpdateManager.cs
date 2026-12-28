using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SaveZonix.Core;
using Zonix.Core;

namespace SaveZonix.Services;

public class UpdateProgressState
{
    public bool IsActive { get; set; }
    public string TargetVersion { get; set; } = "";
    public int Percent { get; set; }
    public long DownloadedBytes { get; set; }
    public long TotalBytes { get; set; }
    public string Status { get; set; } = "Idle";
    public bool IsComplete { get; set; }
    public bool IsError { get; set; }
    public string ErrorMessage { get; set; } = "";
}

public static class SilentUpdateManager
{
    private static readonly Regex SafeSemVerRegex = new(@"^\d+\.\d+\.\d+$", RegexOptions.Compiled);
    private static readonly UpdateProgressState _state = new();
    private static readonly object _lock = new();
    private static CancellationTokenSource? _cts;

    public static UpdateProgressState State => GetSnapshot();

    public static UpdateProgressState GetSnapshot()
    {
        lock (_lock)
        {
            return new UpdateProgressState
            {
                IsActive = _state.IsActive,
                TargetVersion = _state.TargetVersion,
                Percent = _state.Percent,
                DownloadedBytes = _state.DownloadedBytes,
                TotalBytes = _state.TotalBytes,
                Status = _state.Status,
                IsComplete = _state.IsComplete,
                IsError = _state.IsError,
                ErrorMessage = _state.ErrorMessage
            };
        }
    }

    public static bool IsAllowedUpdateUrl(string? downloadUrl, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            error = "Download URL is required.";
            return false;
        }

        if (!Uri.TryCreate(downloadUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "Update URL must use HTTPS.";
            return false;
        }

        if (!StreamSecurityHelper.IsSafePublicDownloadUrl(uri.AbsoluteUri, out var ssrfErr, allowBareYouTubeId: false))
        {
            error = ssrfErr ?? "Blocked update URL.";
            return false;
        }

        bool allowedPrefix = AppConstants.AllowedUpdateUrlPrefixes.Any(p =>
            uri.AbsoluteUri.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        if (!allowedPrefix)
        {
            error = "Update downloads are strictly restricted to official SaveZonix GitHub Releases.";
            return false;
        }

        return true;
    }

    public static bool TryValidateTargetVersion(string? targetVersion, out string sanitizedVersion, out string? error)
    {
        error = null;
        sanitizedVersion = string.Empty;
        string trimmed = (targetVersion ?? "").Trim();

        if (!SafeSemVerRegex.IsMatch(trimmed) || !Version.TryParse(trimmed, out var parsed))
        {
            error = "Target version must follow strict X.Y.Z format.";
            return false;
        }

        if (parsed <= AppConstants.CurrentParsedVersion)
        {
            error = $"Target version {trimmed} is not newer than current version {AppConstants.AppVersion}.";
            return false;
        }

        sanitizedVersion = trimmed;
        return true;
    }

    public static bool StartUpdate(string downloadUrl, string targetVersion, string? expectedSha256 = null)
    {
        if (!IsAllowedUpdateUrl(downloadUrl, out var urlError))
        {
            SetErrorState(urlError ?? "Invalid update URL.");
            return false;
        }

        if (!TryValidateTargetVersion(targetVersion, out string cleanVersion, out var verError))
        {
            SetErrorState(verError ?? "Invalid target version.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) && !Regex.IsMatch(expectedSha256.Trim(), "^[a-fA-F0-9]{64}$"))
        {
            SetErrorState("Expected SHA-256 digest is malformed.");
            return false;
        }

        CancellationTokenSource cts;
        lock (_lock)
        {
            if (_state.IsActive && !_state.IsError && !_state.IsComplete)
            {
                return false;
            }

            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            cts = _cts;

            _state.IsActive = true;
            _state.TargetVersion = cleanVersion;
            _state.Percent = 0;
            _state.DownloadedBytes = 0;
            _state.TotalBytes = 0;
            _state.Status = "Connecting...";
            _state.IsComplete = false;
            _state.IsError = false;
            _state.ErrorMessage = "";
        }

        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            string? setupExe = null;
            try
            {
                string tempFolder = Path.Combine(Path.GetTempPath(), "SaveZonix-Updates");
                Directory.CreateDirectory(tempFolder);
                setupExe = Path.GetFullPath(Path.Combine(tempFolder, $"SaveZonix-Setup-{cleanVersion}.exe"));
                if (!MediaHelper.IsPathInsideDirectory(setupExe, tempFolder))
                {
                    FailRun("Blocked unsafe installer output path.");
                    return;
                }

                using var http = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromMinutes(15), allowAutoRedirect: false);
                http.DefaultRequestHeaders.UserAgent.Clear();
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"SaveZonix-AutoUpdater/{AppConstants.AppVersion}");

                SetStatus("Requesting download...");

                var initialUri = new Uri(downloadUrl.Trim(), UriKind.Absolute);
                using var response = await SendAllowedUpdateRequestAsync(http, initialUri, token);

                if (!response.IsSuccessStatusCode)
                {
                    FailRun($"Server returned HTTP {(int)response.StatusCode}: {response.ReasonPhrase}");
                    return;
                }

                long? expectedLength = response.Content.Headers.ContentLength;
                lock (_lock)
                {
                    _state.TotalBytes = expectedLength ?? 0;
                    _state.Status = "Downloading...";
                }

                long downloaded = 0;
                string computedSha256;
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                await using (var stream = await response.Content.ReadAsStreamAsync(token))
                await using (var fs = new FileStream(setupExe, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    byte[] buffer = new byte[65536];
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), token);
                        sha.AppendData(buffer, 0, read);
                        downloaded += read;

                        lock (_lock)
                        {
                            _state.DownloadedBytes = downloaded;
                            if (expectedLength is > 0)
                            {
                                _state.Percent = (int)Math.Min(100, Math.Round((double)downloaded / expectedLength.Value * 100));
                            }
                        }
                    }

                    await fs.FlushAsync(token);
                    computedSha256 = Convert.ToHexString(sha.GetHashAndReset());
                }

                if (!File.Exists(setupExe) || downloaded < 1024 * 1024)
                {
                    FailRun("Downloaded installer is missing or too small.");
                    return;
                }

                if (expectedLength.HasValue && downloaded != expectedLength.Value)
                {
                    FailRun($"Incomplete download ({downloaded}/{expectedLength.Value} bytes).");
                    return;
                }

                if (!IsValidWindowsPeExecutable(setupExe))
                {
                    FailRun("Downloaded file is not a valid Windows executable (MZ/PE check failed).");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                    !StreamSecurityHelper.ConstantTimeEquals(computedSha256, expectedSha256.Trim().ToUpperInvariant()))
                {
                    FailRun("SHA-256 verification failed for downloaded update.");
                    return;
                }

                if (string.Equals(Environment.GetEnvironmentVariable("SAVEZONIX_REQUIRE_SIGNED_UPDATES"), "true", StringComparison.OrdinalIgnoreCase) &&
                    !HasEmbeddedCertificate(setupExe))
                {
                    FailRun("Update installer rejected: valid Authenticode certificate required.");
                    return;
                }

                // Final pre-launch race-condition guard: never interrupt a download started during setup fetch
                if (DownloadTaskManager.GetActiveSingleTasks().Count > 0)
                {
                    try { if (File.Exists(setupExe)) File.Delete(setupExe); } catch { }
                    lock (_lock)
                    {
                        _state.IsActive = false;
                        _state.Status = "Deferred: active download in progress.";
                    }
                    return;
                }

                SetStatus("Installing...");

                var psi = new ProcessStartInfo
                {
                    FileName = setupExe,
                    Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS",
                    UseShellExecute = true
                };
                var proc = Process.Start(psi);
                if (proc == null)
                {
                    FailRun("Failed to start installer process.");
                    return;
                }
                proc.Dispose();

                lock (_lock)
                {
                    _state.Percent = 100;
                    _state.Status = "Installing...";
                    _state.IsComplete = true;
                    _state.IsActive = false;
                }
            }
            catch (Exception ex)
            {
                try { if (!string.IsNullOrEmpty(setupExe) && File.Exists(setupExe)) File.Delete(setupExe); } catch { }
                FailRun(ex.Message);
            }
            finally
            {
                lock (_lock)
                {
                    if (_cts == cts)
                    {
                        _cts.Dispose();
                        _cts = null;
                    }
                    else
                    {
                        cts.Dispose();
                    }
                }
            }
        }, token);

        return true;
    }

    private static async Task<HttpResponseMessage> SendAllowedUpdateRequestAsync(HttpClient client, Uri initialUri, CancellationToken ct)
    {
        Uri current = initialUri;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!IsAllowedUpdateUrl(current.AbsoluteUri, out var err))
                throw new InvalidOperationException(err ?? "Blocked redirect outside official GitHub Releases.");

            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                Uri next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(current, resp.Headers.Location);
                resp.Dispose();
                current = next;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("Exceeded maximum redirects during update check.");
    }

    internal static bool IsValidWindowsPeExecutable(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            if (fs.Length < 64) return false;
            Span<byte> hdr = stackalloc byte[2];
            return fs.Read(hdr) == 2 && hdr[0] == (byte)'M' && hdr[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    private static bool HasEmbeddedCertificate(string filePath)
    {
        try
        {
            #pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
            #pragma warning restore SYSLIB0057
            return cert.Verify();
        }
        catch
        {
            return false;
        }
    }

    private static void SetStatus(string status)
    {
        lock (_lock)
        {
            _state.Status = status;
        }
    }

    private static void SetErrorState(string msg) => FailRun(msg);

    private static void FailRun(string msg)
    {
        lock (_lock)
        {
            _state.IsError = true;
            _state.ErrorMessage = msg;
            _state.Status = "Failed";
            _state.IsActive = false;
            _state.IsComplete = false;
        }
    }
}
