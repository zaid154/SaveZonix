using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveZonix.Core;

public static class MediaHelper
{
    private static readonly object _extensionZipLock = new();
    private static readonly Regex ValidBitrateRegex = new(@"^\d{2,4}[kKmM]$", RegexOptions.Compiled);
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string GetFfmpegPath() => ResolveMediaToolPath("ffmpeg");

    public static string GetFfprobePath() => ResolveMediaToolPath("ffprobe");

    private static string ResolveMediaToolPath(string toolBaseName)
    {
        string exeName = OperatingSystem.IsWindows() ? $"{toolBaseName}.exe" : toolBaseName;
        string[] candidates =
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName),
            Path.Combine(Directory.GetCurrentDirectory(), exeName),
            Path.Combine(Directory.GetCurrentDirectory(), "SaveZonix-App", exeName),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", exeName),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", exeName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SaveZonix", exeName)
        };

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path)) return Path.GetFullPath(path);
            }
            catch { }
        }

        return toolBaseName;
    }

    public static void SafeKillProcessTree(Process? process)
    {
        if (process == null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// Executes an external binary safely via ArgumentList with concurrent stdout/stderr draining,
    /// bounded capture, timeout enforcement, and automatic process-tree termination on cancel/timeout.
    /// </summary>
    public static async Task<(bool Success, int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        Process? proc = null;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        try
        {
            proc = Process.Start(psi);
            if (proc == null) return (false, -1, "", "Failed to start process.", false);

            var stdoutTask = ReadBoundedStreamAsync(proc.StandardOutput, 16384, linkedCts.Token);
            var stderrTask = ReadBoundedStreamAsync(proc.StandardError, 16384, linkedCts.Token);

            await proc.WaitForExitAsync(linkedCts.Token);
            proc.WaitForExit();

            string stdOut = await stdoutTask;
            string stdErr = await stderrTask;
            return (proc.ExitCode == 0, proc.ExitCode, stdOut, stdErr, false);
        }
        catch (OperationCanceledException)
        {
            SafeKillProcessTree(proc);
            bool wasTimeout = !ct.IsCancellationRequested;
            return (false, -1, "", wasTimeout ? $"Process timed out after {timeout.TotalSeconds:F0}s" : "Cancelled", wasTimeout);
        }
        catch (Exception ex)
        {
            SafeKillProcessTree(proc);
            return (false, -2, "", ex.Message, false);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedStreamAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 1024));
        char[] buf = new char[2048];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
            {
                if (sb.Length < maxChars)
                {
                    int toCopy = Math.Min(read, maxChars - sb.Length);
                    sb.Append(buf, 0, toCopy);
                }
            }
        }
        catch { }
        return sb.ToString();
    }

    public static async Task<bool> MuxVideoAndAudioAsync(
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(videoPath) || !File.Exists(audioPath)) return false;

        string ffmpegPath = GetFfmpegPath();
        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        string audioExt = Path.GetExtension(audioPath).ToLowerInvariant();
        bool isMp4 = ext is ".mp4" or ".m4v" or ".mov";
        bool audioNeedsTranscodeForMp4 = isMp4 && (audioExt is ".webm" or ".opus" or ".ogg");

        // When outputting MP4 with a native AAC/M4A/MP4 audio track, stream-copy both tracks losslessly.
        // Only if no native AAC track exists (e.g. Opus in .webm), transcode audio to AAC 256k while keeping video lossless (-c:v copy).
        if (!audioNeedsTranscodeForMp4)
        {
            var fastArgs = new List<string>
            {
                "-nostdin", "-i", videoPath, "-i", audioPath,
                "-c", "copy", "-map", "0:v:0", "-map", "1:a:0?"
            };
            if (isMp4)
            {
                fastArgs.Add("-movflags");
                fastArgs.Add("+faststart");
            }
            fastArgs.Add("-y");
            fastArgs.Add(outputPath);

            var fastRes = await RunProcessAsync(ffmpegPath, fastArgs, TimeSpan.FromMinutes(10), ct);
            if (fastRes.Success && File.Exists(outputPath) && new FileInfo(outputPath).Length > 1024)
                return true;
        }

        var fallbackArgs = new List<string>
        {
            "-nostdin", "-i", videoPath, "-i", audioPath,
            "-c:v", "copy", "-c:a", isMp4 ? "aac" : "libopus", "-b:a", "256k",
            "-map", "0:v:0", "-map", "1:a:0?"
        };
        if (isMp4)
        {
            fallbackArgs.Add("-movflags");
            fallbackArgs.Add("+faststart");
        }
        fallbackArgs.Add("-y");
        fallbackArgs.Add(outputPath);

        var fallbackRes = await RunProcessAsync(ffmpegPath, fallbackArgs, TimeSpan.FromMinutes(10), ct);
        return fallbackRes.Success && File.Exists(outputPath) && new FileInfo(outputPath).Length > 1024;
    }

    public static async Task<bool> ExtractAudioAsync(
        string inputVideoPath,
        string outputAudioPath,
        string bitrate = "320k",
        string format = "mp3",
        CancellationToken ct = default)
    {
        if (!File.Exists(inputVideoPath)) return false;

        string safeBitrate = ValidBitrateRegex.IsMatch(bitrate?.Trim() ?? "") ? bitrate!.Trim() : "320k";
        string ffmpegPath = GetFfmpegPath();
        bool isM4a = format.Equals("m4a", StringComparison.OrdinalIgnoreCase);

        if (isM4a)
        {
            var copyArgs = new[] { "-nostdin", "-i", inputVideoPath, "-vn", "-c:a", "copy", "-y", outputAudioPath };
            var copyRes = await RunProcessAsync(ffmpegPath, copyArgs, TimeSpan.FromMinutes(5), ct);
            if (copyRes.Success && File.Exists(outputAudioPath) && new FileInfo(outputAudioPath).Length > 1024)
                return true;
        }

        var args = new List<string> { "-nostdin", "-i", inputVideoPath, "-vn" };
        if (isM4a)
        {
            args.AddRange(new[] { "-c:a", "aac", "-b:a", safeBitrate, "-ar", "48000" });
        }
        else
        {
            args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", safeBitrate, "-ar", "44100", "-id3v2_version", "3" });
        }
        args.AddRange(new[] { "-threads", "2", "-y", outputAudioPath });

        var res = await RunProcessAsync(ffmpegPath, args, TimeSpan.FromMinutes(5), ct);
        return res.Success && File.Exists(outputAudioPath) && new FileInfo(outputAudioPath).Length > 1024;
    }

    public static string HashPassword(string password)
    {
        return BCrypt.Net.BCrypt.HashPassword(password, workFactor: 11);
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        if (storedHash.StartsWith("$2a$") || storedHash.StartsWith("$2b$") || storedHash.StartsWith("$2y$"))
        {
            try
            {
                return BCrypt.Net.BCrypt.Verify(password, storedHash);
            }
            catch
            {
                return false;
            }
        }

        // Constant-time legacy SHA-256 salted hash check
        byte[] computed = SHA256.HashData(Encoding.UTF8.GetBytes(password + "SaveZonix_Salt_2026"));
        string computedBase64 = Convert.ToBase64String(computed);
        return Zonix.Core.StreamSecurityHelper.ConstantTimeEquals(computedBase64, storedHash);
    }

    public static (int? Season, int? Episode, string? EpisodeTag) ExtractSeasonAndEpisode(string? urlOrText)
    {
        if (string.IsNullOrWhiteSpace(urlOrText)) return (null, null, null);

        var matchBoth = Regex.Match(urlOrText, @"[?&](?:season|s)=(\d+).*?[?&](?:episode|e|ep)=(\d+)", RegexOptions.IgnoreCase);
        if (!matchBoth.Success)
        {
            matchBoth = Regex.Match(urlOrText, @"[?&](?:episode|e|ep)=(\d+).*?[?&](?:season|s)=(\d+)", RegexOptions.IgnoreCase);
            if (matchBoth.Success &&
                int.TryParse(matchBoth.Groups[1].Value, out int ep) &&
                int.TryParse(matchBoth.Groups[2].Value, out int sea))
            {
                return (sea, ep, $"S{sea:D2}E{ep:D2}");
            }
        }
        else if (int.TryParse(matchBoth.Groups[1].Value, out int sea) &&
                 int.TryParse(matchBoth.Groups[2].Value, out int ep))
        {
            return (sea, ep, $"S{sea:D2}E{ep:D2}");
        }

        var pathMatch = Regex.Match(urlOrText, @"(?:\b|[/-])(?:season|s)[_-]?(\d+)[/-](?:episode|e|ep)[_-]?(\d+)\b", RegexOptions.IgnoreCase);
        if (pathMatch.Success &&
            int.TryParse(pathMatch.Groups[1].Value, out int pSea) &&
            int.TryParse(pathMatch.Groups[2].Value, out int pEp))
        {
            return (pSea, pEp, $"S{pSea:D2}E{pEp:D2}");
        }

        var sXeMatch = Regex.Match(urlOrText, @"\b[sS](\d+)[eE](\d+)\b", RegexOptions.IgnoreCase);
        if (sXeMatch.Success &&
            int.TryParse(sXeMatch.Groups[1].Value, out int sSea) &&
            int.TryParse(sXeMatch.Groups[2].Value, out int sEp))
        {
            return (sSea, sEp, $"S{sSea:D2}E{sEp:D2}");
        }

        var singleEpMatch = Regex.Match(urlOrText, @"[?&](?:episode|ep|e)=(\d+)", RegexOptions.IgnoreCase);
        if (!singleEpMatch.Success)
        {
            singleEpMatch = Regex.Match(urlOrText, @"(?:\b|[/-])(?:episode|ep)[_-]?(\d+)\b", RegexOptions.IgnoreCase);
        }
        if (singleEpMatch.Success && int.TryParse(singleEpMatch.Groups[1].Value, out int onlyEp))
        {
            return (null, onlyEp, $"E{onlyEp:D2}");
        }

        return (null, null, null);
    }

    public static string CleanDisplayTitle(string? title, bool stripYouTubeSuffix = true)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        string cleaned = Regex.Replace(title.Trim(), @"^\(\d+\)\s*", "");
        if (stripYouTubeSuffix)
        {
            cleaned = Regex.Replace(cleaned, @"\s*[-–—|•]\s*YouTube(?:\s+Music)?$", "", RegexOptions.IgnoreCase);
        }
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        return cleaned;
    }

    public static string FormatShortResolutionBadge(int height, string? fallbackLabel = null)
    {
        if (height >= 4320) return "8K";
        if (height >= 2160) return "4K";
        if (height >= 1440) return "2K";
        if (height >= 1080) return "1080p";
        if (height >= 720) return "720p";
        if (height >= 480) return "480p";
        if (height >= 360) return "360p";
        if (height > 0) return $"{height}p";
        return string.IsNullOrWhiteSpace(fallbackLabel) ? "HD" : fallbackLabel.Trim();
    }

    public static string FormatDatabaseResolutionLabel(int height, string? fallbackLabel = null)
    {
        if (height >= 4320) return "4320p (8K)";
        if (height >= 2160) return "2160p (4K)";
        if (height >= 1440) return "1440p (2K)";
        if (height >= 1080) return "1080p";
        if (height >= 720) return "720p";
        if (height >= 480) return "480p";
        if (height >= 360) return "360p";
        if (height > 0) return $"{height}p";
        return string.IsNullOrWhiteSpace(fallbackLabel) ? "Original" : fallbackLabel.Trim();
    }

    private static readonly Regex YtVideoIdExtractRegex = new(@"(?:youtu\.be\/|[?&]v=|\/embed\/|\/v\/|\/shorts\/|\/live\/|\/vi\/)([a-zA-Z0-9_-]{11})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? ExtractYouTubeVideoId(string? urlOrThumb)
    {
        if (string.IsNullOrWhiteSpace(urlOrThumb)) return null;
        string trimmed = urlOrThumb.Trim();
        if (Regex.IsMatch(trimmed, @"^[a-zA-Z0-9_-]{11}$")) return trimmed;
        var m = YtVideoIdExtractRegex.Match(trimmed);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// Ensures YouTube watch URLs include the full ?v={videoId} query parameter instead of a bare /watch URL.
    /// </summary>
    public static string NormalizeYouTubeSourceUrl(string? url, string? thumbnailUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            string? idFromThumbOnly = ExtractYouTubeVideoId(thumbnailUrl);
            return !string.IsNullOrEmpty(idFromThumbOnly) ? $"https://www.youtube.com/watch?v={idFromThumbOnly}" : string.Empty;
        }

        string trimmed = url.Trim();
        bool isYt = trimmed.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("youtu.be", StringComparison.OrdinalIgnoreCase);
        if (!isYt) return trimmed;

        string? vid = ExtractYouTubeVideoId(trimmed) ?? ExtractYouTubeVideoId(thumbnailUrl);
        if (!string.IsNullOrEmpty(vid) && !trimmed.Contains("playlist?", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Contains("list=", StringComparison.OrdinalIgnoreCase) &&
                Regex.Match(trimmed, @"[?&]list=([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase) is { Success: true } listM)
            {
                return $"https://www.youtube.com/watch?v={vid}&list={listM.Groups[1].Value}";
            }
            return $"https://www.youtube.com/watch?v={vid}";
        }

        return trimmed;
    }

    public static string NormalizeVideoCodecName(string? rawCodec)
    {
        if (string.IsNullOrWhiteSpace(rawCodec)) return "H.264";
        string c = rawCodec.Trim().ToLowerInvariant();
        if (c.StartsWith("av01") || c == "av1") return "AV1";
        if (c.StartsWith("vp09") || c.StartsWith("vp9")) return "VP9";
        if (c.StartsWith("vp08") || c.StartsWith("vp8")) return "VP8";
        if (c.StartsWith("avc") || c.Contains("264")) return "H.264";
        if (c.StartsWith("hvc") || c.StartsWith("hev") || c.Contains("265")) return "HEVC";
        return rawCodec.Split('.')[0].ToUpperInvariant();
    }

    public static string FormatEpisodeTitle(string baseTitle, string? urlOrText)
    {
        if (string.IsNullOrWhiteSpace(baseTitle)) baseTitle = "Video";
        string cleanBase = CleanDisplayTitle(baseTitle, stripYouTubeSuffix: true);
        cleanBase = Regex.Replace(cleanBase, @"^Watch\s+", "", RegexOptions.IgnoreCase);
        cleanBase = Regex.Replace(cleanBase, @"\s*[-–—|•/]\s*(?:PixelFlix|Watch Free|Free HD|CleanStream).*$", "", RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(cleanBase)) cleanBase = "Video";

        var (season, episode, epTag) = ExtractSeasonAndEpisode(urlOrText);
        if (!string.IsNullOrEmpty(epTag))
        {
            if (!cleanBase.Contains(epTag, StringComparison.OrdinalIgnoreCase) &&
                !(season.HasValue && episode.HasValue && cleanBase.Contains($"S{season.Value}", StringComparison.OrdinalIgnoreCase) && cleanBase.Contains($"E{episode.Value}", StringComparison.OrdinalIgnoreCase)))
            {
                return $"{cleanBase} - {epTag}";
            }
        }
        return cleanBase;
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "video.mp4";

        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        invalid.Add('|');
        invalid.Add(':');
        invalid.Add('*');
        invalid.Add('?');
        invalid.Add('"');
        invalid.Add('<');
        invalid.Add('>');
        invalid.Add('/');
        invalid.Add('\\');

        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(invalid.Contains(c) ? '-' : c);
        }

        string clean = Regex.Replace(sb.ToString(), @"[-]{2,}", "-");
        clean = Regex.Replace(clean, @"\s{2,}", " ").Trim(' ', '.', '-');
        if (string.IsNullOrWhiteSpace(clean)) return "video.mp4";

        string ext = Path.GetExtension(clean);
        string stem = string.IsNullOrEmpty(ext) ? clean : Path.GetFileNameWithoutExtension(clean);
        if (WindowsReservedNames.Contains(stem))
        {
            stem = "_" + stem;
        }
        if (stem.Length > 180)
        {
            stem = stem[..180].TrimEnd(' ', '.', '-');
        }
        return string.IsNullOrEmpty(ext) ? stem : $"{stem}{ext}";
    }

    public static string FindRootWithWwwroot()
    {
        string[] candidates =
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            Path.Combine(AppContext.BaseDirectory, ".."),
            Path.Combine(AppContext.BaseDirectory, "..", ".."),
            Path.Combine(AppContext.BaseDirectory, "..", "..", ".."),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..")
        };

        foreach (var dir in candidates)
        {
            try
            {
                var full = Path.GetFullPath(dir);
                var testWwwroot = Path.Combine(full, "wwwroot");
                if (Directory.Exists(testWwwroot) && File.Exists(Path.Combine(testWwwroot, "style.css")))
                {
                    return full;
                }
            }
            catch { }
        }

        return AppContext.BaseDirectory;
    }

    public static HttpClient CreateConfiguredHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            },
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            UseCookies = false,
            MaxConnectionsPerServer = 200,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept", "*/*");
        client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    public static bool IsPathInsideDirectory(string candidatePath, string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootDirectory))
            return false;

        try
        {
            string fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string fullCandidate = Path.GetFullPath(candidatePath);

            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return fullCandidate.StartsWith(fullRoot, cmp) ||
                   string.Equals(fullCandidate + Path.DirectorySeparatorChar, fullRoot, cmp);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResolveConfinedSubfolder(string? folder, out string resolvedFolder)
    {
        string downloadsRoot = GetDownloadsDirectory();
        resolvedFolder = downloadsRoot;

        if (string.IsNullOrWhiteSpace(folder)) return true;

        string trimmed = folder.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;

        try
        {
            string candidate = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(downloadsRoot, trimmed));

            if (!IsPathInsideDirectory(candidate, downloadsRoot))
                return false;

            resolvedFolder = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string GetAvailableUniqueFilePath(string folder, string fileName)
    {
        string safeFileName = SanitizeFileName(Path.GetFileName(fileName));
        if (string.IsNullOrWhiteSpace(safeFileName)) safeFileName = "download.mp4";

        string safeFolder = Path.GetFullPath(folder);
        string candidate = Path.GetFullPath(Path.Combine(safeFolder, safeFileName));
        if (!IsPathInsideDirectory(candidate, safeFolder))
        {
            candidate = Path.Combine(safeFolder, "download.mp4");
        }

        if (!File.Exists(candidate)) return candidate;

        string nameWithoutExt = Path.GetFileNameWithoutExtension(safeFileName);
        string ext = Path.GetExtension(safeFileName);
        for (int i = 1; i <= 500; i++)
        {
            string numbered = Path.Combine(safeFolder, $"{nameWithoutExt} ({i}){ext}");
            if (!File.Exists(numbered)) return numbered;
        }
        return Path.Combine(safeFolder, $"{nameWithoutExt}_{Guid.NewGuid().ToString("N")[..8]}{ext}");
    }

    public static string GetDownloadsDirectory()
    {
        string? envDir = Environment.GetEnvironmentVariable("SAVEZONIX_DOWNLOADS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            try
            {
                string fullEnv = Path.GetFullPath(envDir.Trim());
                Directory.CreateDirectory(fullEnv);
                if (Directory.Exists(fullEnv)) return fullEnv;
            }
            catch { }
        }

        string userDownloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SaveZonix");
        if (!Directory.Exists(userDownloads))
        {
            try { Directory.CreateDirectory(userDownloads); } catch { }
        }
        if (Directory.Exists(userDownloads)) return Path.GetFullPath(userDownloads);

        string localDownloads = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Downloads", "SaveZonix");
        if (!Directory.Exists(localDownloads))
        {
            try { Directory.CreateDirectory(localDownloads); } catch { }
        }
        return Path.GetFullPath(localDownloads);
    }

    /// <summary>
    /// Strictly resolves media files confined inside the SaveZonix Downloads directory.
    /// Prevents arbitrary file read / LFI outside the downloads root.
    /// </summary>
    public static async Task<string?> ResolveMediaFilePathAsync(
        string? path,
        string? id,
        string? fileName,
        StreamHelper.Services.IDownloadHistoryService? historyService)
    {
        string baseDir = GetDownloadsDirectory();

        if (!string.IsNullOrWhiteSpace(path))
        {
            string trimmedPath = path.Trim();
            if (!trimmedPath.StartsWith("\\\\", StringComparison.Ordinal))
            {
                try
                {
                    string candidate = Path.IsPathRooted(trimmedPath)
                        ? Path.GetFullPath(trimmedPath)
                        : Path.GetFullPath(Path.Combine(baseDir, trimmedPath));

                    if (IsPathInsideDirectory(candidate, baseDir) && File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        string targetFileName = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(targetFileName) && !string.IsNullOrWhiteSpace(id) && historyService != null)
        {
            try
            {
                var item = await historyService.GetDownloadByIdAsync(id);
                if (item != null && !string.IsNullOrWhiteSpace(item.FileName))
                {
                    targetFileName = Path.GetFileName(item.FileName);
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(targetFileName))
        {
            targetFileName = SanitizeFileName(targetFileName);
            string direct = Path.GetFullPath(Path.Combine(baseDir, targetFileName));
            if (IsPathInsideDirectory(direct, baseDir) && File.Exists(direct))
                return direct;

            try
            {
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string stem = Path.GetFileNameWithoutExtension(targetFileName);
                string ext = Path.GetExtension(targetFileName);

                foreach (var candidateFile in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                             .OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    string candName = Path.GetFileName(candidateFile);
                    if (string.Equals(candName, targetFileName, cmp))
                        return Path.GetFullPath(candidateFile);

                    if (!string.IsNullOrEmpty(stem) &&
                        candName.StartsWith(stem + " (", cmp) &&
                        string.Equals(Path.GetExtension(candName), ext, cmp))
                    {
                        return Path.GetFullPath(candidateFile);
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0):F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{(bytes / (1024.0 * 1024.0)):F1} MB";
        return $"{(bytes / (1024.0 * 1024.0 * 1024.0)):F2} GB";
    }

    public static string? GetExtensionDirectory()
    {
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SaveZonix", "Extension"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Extension"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SaveZonix-App", "Extension"),
            Path.Combine(Directory.GetCurrentDirectory(), "SaveZonix-App", "Extension"),
            Path.Combine(Directory.GetCurrentDirectory(), "Extension"),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Extension"),
            Path.Combine(AppContext.BaseDirectory, "Extension")
        };

        foreach (var rawPath in candidates)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                var full = Path.GetFullPath(rawPath);
                if (Directory.Exists(full) &&
                    File.Exists(Path.Combine(full, "manifest.json")) &&
                    Directory.Exists(Path.Combine(full, "src")))
                {
                    return full;
                }
            }
            catch { }
        }

        foreach (var rawPath in candidates)
        {
            try
            {
                var full = Path.GetFullPath(rawPath);
                if (Directory.Exists(full) && File.Exists(Path.Combine(full, "manifest.json")))
                {
                    return full;
                }
            }
            catch { }
        }

        return null;
    }

    public static string? EnsureExtensionZipExists()
    {
        lock (_extensionZipLock)
        {
            try
            {
                string? extDir = GetExtensionDirectory();
                if (string.IsNullOrEmpty(extDir)) return null;

                string wwwrootDir = Path.Combine(FindRootWithWwwroot(), "wwwroot");
                if (!Directory.Exists(wwwrootDir))
                {
                    wwwrootDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
                }
                if (!Directory.Exists(wwwrootDir)) Directory.CreateDirectory(wwwrootDir);

                string zipPath = Path.Combine(wwwrootDir, "SaveZonix-Extension.zip");
                string manifestPath = Path.Combine(extDir, "manifest.json");

                bool needsRebuild = !File.Exists(zipPath) || new FileInfo(zipPath).Length == 0;
                if (!needsRebuild && File.Exists(manifestPath))
                {
                    needsRebuild = File.GetLastWriteTimeUtc(manifestPath) > File.GetLastWriteTimeUtc(zipPath);
                }

                if (needsRebuild)
                {
                    string tempZip = Path.Combine(wwwrootDir, $".ext_{Guid.NewGuid():N}.tmp");
                    try
                    {
                        System.IO.Compression.ZipFile.CreateFromDirectory(
                            extDir,
                            tempZip,
                            System.IO.Compression.CompressionLevel.Fastest,
                            includeBaseDirectory: false);
                        File.Move(tempZip, zipPath, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                    }
                }

                return zipPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Zip Notice] {ex.Message}");
                return null;
            }
        }
    }

    public static void OpenBrowser(string url)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase))
            return;

        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OpenBrowser Notice] Failed to launch default browser: {ex.Message}");
        }
    }
}
