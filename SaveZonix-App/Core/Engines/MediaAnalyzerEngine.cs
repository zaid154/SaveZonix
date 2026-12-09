using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace Zonix.Core.Engines;

public record MediaStreamOption(
    string Quality,
    string Container,
    long SizeBytes,
    string FormattedSize,
    string Url,
    int BitrateKbps,
    bool HasVideo,
    bool HasAudio
);

public record MediaMetadataResult(
    bool Success,
    string Title,
    string Author,
    string ThumbnailUrl,
    int DurationSeconds,
    string FormattedDuration,
    string Description,
    List<MediaStreamOption> VideoStreams,
    List<MediaStreamOption> AudioStreams,
    List<string> AvailableSubtitles,
    string ErrorMessage = "",
    string SourcePlatform = "Generic"
);

/// <summary>
/// Fault-Isolated Media Analyzer Engine with Per-Host Circuit-Breaker Protection &amp; SSRF Safety.
/// </summary>
public class MediaAnalyzerEngine : IDisposable
{
    private sealed class HostCircuitState
    {
        public readonly object Lock = new();
        public int ConsecutiveFailures;
        public DateTime OpenUntilUtc = DateTime.MinValue;
    }

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly YoutubeClient _youtubeClient;
    private readonly ConcurrentDictionary<string, HostCircuitState> _hostBreakers = new(StringComparer.OrdinalIgnoreCase);

    public MediaAnalyzerEngine(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromSeconds(30));
            _ownsHttpClient = true;
        }

        _youtubeClient = YouTubeClientFactory.SharedClient;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>
    /// Analyzes any media URL (YouTube, Direct MP4, CDN, HLS) and returns structured stream metadata.
    /// Fully shielded against SSRF, network timeouts, and malformed responses.
    /// </summary>
    public async Task<MediaMetadataResult> AnalyzeUrlAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new MediaMetadataResult(false, "", "", "", 0, "00:00", "", [], [], [], "URL cannot be empty.");
        }

        url = Zonix.Core.Extractors.ExtractorDispatcher.NormalizeTargetUrl(url);
        if (!StreamSecurityHelper.IsSafePublicDownloadUrl(url, out var urlError, allowBareYouTubeId: false))
        {
            return new MediaMetadataResult(false, "", "", "", 0, "00:00", "", [], [], [], urlError ?? "Invalid or unsafe URL.");
        }

        string hostKey = Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : "unknown";
        var breaker = _hostBreakers.GetOrAdd(hostKey, _ => new HostCircuitState());

        DateTime blockedUntil;
        lock (breaker.Lock)
        {
            blockedUntil = breaker.OpenUntilUtc;
        }

        if (DateTime.UtcNow < blockedUntil)
        {
            int waitSec = Math.Max(1, (int)Math.Ceiling((blockedUntil - DateTime.UtcNow).TotalSeconds));
            return new MediaMetadataResult(
                false, "", "", "", 0, "00:00", "", [], [], [],
                $"Circuit breaker active for {hostKey} due to recent upstream failures. Retrying in {waitSec}s."
            );
        }

        try
        {
            if (IsYouTubeUri(parsedUri))
            {
                var ytRes = await AnalyzeYouTubeAsync(url, ct);
                ResetCircuitBreaker(breaker);
                return ytRes;
            }

            var directRes = await AnalyzeGenericStreamAsync(url, parsedUri!, ct);
            if (directRes.Success)
            {
                ResetCircuitBreaker(breaker);
            }
            else
            {
                RecordFailure(breaker);
            }
            return directRes;
        }
        catch (OperationCanceledException)
        {
            return new MediaMetadataResult(false, "", "", "", 0, "00:00", "", [], [], [], "Media analysis request timed out or cancelled.");
        }
        catch (Exception ex)
        {
            RecordFailure(breaker);
            CrashGuard.LogCrashEvent($"MediaAnalyzerEngine.AnalyzeUrlAsync({url})", ex);
            return new MediaMetadataResult(
                false, "", "", "", 0, "00:00", "", [], [], [],
                $"Analysis failed: {ex.Message}"
            );
        }
    }

    private async Task<MediaMetadataResult> AnalyzeYouTubeAsync(string url, CancellationToken ct)
    {
        var video = await _youtubeClient.Videos.GetAsync(url, ct);
        var manifest = await _youtubeClient.Videos.Streams.GetManifestAsync(video.Id, ct);

        var videoStreams = new List<MediaStreamOption>();
        var audioStreams = new List<MediaStreamOption>();

        // Extract video muxed & video-only streams
        var muxed = manifest.GetMuxedStreams();
        foreach (var s in muxed.OrderByDescending(s => s.VideoQuality.MaxHeight))
        {
            videoStreams.Add(new MediaStreamOption(
                Quality: $"{s.VideoQuality.Label}",
                Container: s.Container.Name,
                SizeBytes: s.Size.Bytes,
                FormattedSize: FormatBytes(s.Size.Bytes),
                Url: s.Url,
                BitrateKbps: (int)(s.Bitrate.KiloBitsPerSecond),
                HasVideo: true,
                HasAudio: true
            ));
        }

        var videoOnly = manifest.GetVideoOnlyStreams();
        foreach (var s in videoOnly.OrderByDescending(s => s.VideoQuality.MaxHeight))
        {
            // Avoid duplicates of already available resolutions in muxed if muxed has higher bitrate
            if (!videoStreams.Any(v => v.Quality == s.VideoQuality.Label && v.Container == s.Container.Name))
            {
                videoStreams.Add(new MediaStreamOption(
                    Quality: $"{s.VideoQuality.Label} (HQ)",
                    Container: s.Container.Name,
                    SizeBytes: s.Size.Bytes,
                    FormattedSize: FormatBytes(s.Size.Bytes),
                    Url: s.Url,
                    BitrateKbps: (int)(s.Bitrate.KiloBitsPerSecond),
                    HasVideo: true,
                    HasAudio: false
                ));
            }
        }

        // Extract audio streams
        var audioOnly = manifest.GetAudioOnlyStreams();
        foreach (var a in audioOnly.OrderByDescending(a => a.Bitrate))
        {
            audioStreams.Add(new MediaStreamOption(
                Quality: $"{Math.Round(a.Bitrate.KiloBitsPerSecond)} kbps",
                Container: a.Container.Name,
                SizeBytes: a.Size.Bytes,
                FormattedSize: FormatBytes(a.Size.Bytes),
                Url: a.Url,
                BitrateKbps: (int)(a.Bitrate.KiloBitsPerSecond),
                HasVideo: false,
                HasAudio: true
            ));
        }

        // Probe subtitles
        var subtitleLangs = new List<string>();
        try
        {
            var trackManifest = await _youtubeClient.Videos.ClosedCaptions.GetManifestAsync(video.Id, ct);
            subtitleLangs = trackManifest.Tracks.Select(t => $"{t.Language.Name} ({t.Language.Code})").Distinct().ToList();
        }
        catch { }

        int durSec = (int)(video.Duration?.TotalSeconds ?? 0);
        string formattedDur = video.Duration.HasValue
            ? (video.Duration.Value.TotalHours >= 1 ? video.Duration.Value.ToString(@"hh\:mm\:ss") : video.Duration.Value.ToString(@"mm\:ss"))
            : "00:00";

        string thumb = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url
                       ?? $"https://i.ytimg.com/vi/{video.Id}/hqdefault.jpg";

        return new MediaMetadataResult(
            Success: true,
            Title: video.Title,
            Author: video.Author.ChannelTitle,
            ThumbnailUrl: thumb,
            DurationSeconds: durSec,
            FormattedDuration: formattedDur,
            Description: video.Description,
            VideoStreams: videoStreams,
            AudioStreams: audioStreams,
            AvailableSubtitles: subtitleLangs,
            SourcePlatform: "YouTube"
        );
    }

    private async Task<MediaMetadataResult> AnalyzeGenericStreamAsync(string url, Uri targetUri, CancellationToken ct)
    {
        string? cookieHdr = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(targetUri);

        HttpResponseMessage? resp = null;
        try
        {
            resp = await StreamSecurityHelper.SendPublicWithSafeRedirectsAsync(_httpClient, uri =>
            {
                var req = new HttpRequestMessage(HttpMethod.Head, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                if (!string.IsNullOrEmpty(cookieHdr))
                    req.Headers.TryAddWithoutValidation("Cookie", cookieHdr);
                return req;
            }, targetUri, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                resp = null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            resp?.Dispose();
            resp = null;
        }

        try
        {
            if (resp == null)
            {
                resp = await StreamSecurityHelper.SendPublicWithSafeRedirectsAsync(_httpClient, uri =>
                {
                    var getReq = new HttpRequestMessage(HttpMethod.Get, uri);
                    getReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1024);
                    getReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                    if (!string.IsNullOrEmpty(cookieHdr))
                        getReq.Headers.TryAddWithoutValidation("Cookie", cookieHdr);
                    return getReq;
                }, targetUri, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new MediaMetadataResult(
                    false, "", "", "", 0, "00:00", "", [], [], [],
                    $"Upstream server returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})."
                );
            }

            long length = (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange?.Length is long crLen)
                ? crLen
                : (resp.Content.Headers.ContentLength ?? 0);

            string contentType = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return new MediaMetadataResult(
                    false, "", "", "", 0, "00:00", "", [], [], [],
                    "Target URL returned an HTML webpage rather than a direct downloadable media stream."
                );
            }

            string fileName = Path.GetFileName(targetUri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "Direct_Media_Stream";

            string container = InferContainerExtension(contentType, targetUri.AbsolutePath);
            bool isAudioOnly = contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || container is "mp3" or "m4a" or "aac";

            var streams = new List<MediaStreamOption>
            {
                new MediaStreamOption(
                    Quality: isAudioOnly ? "Original Audio" : "Original Source",
                    Container: container,
                    SizeBytes: length,
                    FormattedSize: FormatBytes(length),
                    Url: url,
                    BitrateKbps: 0,
                    HasVideo: !isAudioOnly,
                    HasAudio: true
                )
            };

            return new MediaMetadataResult(
                Success: true,
                Title: fileName,
                Author: targetUri.Host,
                ThumbnailUrl: "",
                DurationSeconds: 0,
                FormattedDuration: "Unknown",
                Description: $"Direct CDN stream ({contentType})",
                VideoStreams: isAudioOnly ? [] : streams,
                AudioStreams: isAudioOnly ? streams : [],
                AvailableSubtitles: [],
                SourcePlatform: container == "m3u8" ? "HLS" : "DirectCDN"
            );
        }
        finally
        {
            resp?.Dispose();
        }
    }

    private static string InferContainerExtension(string contentType, string path)
    {
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
            return "m3u8";
        if (contentType.Contains("webm", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
            return "webm";
        if (contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            return "mp3";
        if (contentType.Contains("mp4", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
            return path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) ? "m4a" : "mp4";
        return "mp4";
    }

    private static void RecordFailure(HostCircuitState breaker)
    {
        lock (breaker.Lock)
        {
            breaker.ConsecutiveFailures++;
            if (breaker.ConsecutiveFailures >= 5)
            {
                breaker.OpenUntilUtc = DateTime.UtcNow.AddSeconds(15);
            }
        }
    }

    private static void ResetCircuitBreaker(HostCircuitState breaker)
    {
        lock (breaker.Lock)
        {
            breaker.ConsecutiveFailures = 0;
            breaker.OpenUntilUtc = DateTime.MinValue;
        }
    }

    private static bool IsYouTubeUri(Uri? uri)
    {
        if (uri == null) return false;
        string h = uri.Host;
        return h.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
               || h.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
               || h.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
               || h.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || h.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "Unknown";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unitIndex = 0;
        double size = bytes;
        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }
        return $"{size:0.##} {units[unitIndex]}";
    }
}
