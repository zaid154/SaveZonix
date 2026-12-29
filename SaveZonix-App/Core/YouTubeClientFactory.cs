using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos.Streams;
using Zonix.Core.Engines;

namespace Zonix.Core;

/// <summary>
/// Centralized Factory for YouTube clients with optimized network sockets,
/// compression, and live CookieVault session injection.
/// </summary>
public static class YouTubeClientFactory
{
    private sealed class CookieVaultDelegatingHandler : DelegatingHandler
    {
        public CookieVaultDelegatingHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null && !request.Headers.Contains("Cookie"))
            {
                string? cookieHeader = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(request.RequestUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static readonly HttpClient _sharedHttpClient = CreateConfiguredHttpClient();
    private static readonly YoutubeClient _sharedClient = new(_sharedHttpClient);

    private static HttpClient CreateConfiguredHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 100,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            UseCookies = false
        };

        var client = new HttpClient(new CookieVaultDelegatingHandler(handler), disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        // Preserve YoutubeExplode's per-client User-Agent headers rather than pinning Android globally.
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        return client;
    }

    /// <summary>
    /// Returns the shared, optimized YoutubeClient instance.
    /// </summary>
    public static YoutubeClient SharedClient => _sharedClient;

    /// <summary>
    /// Returns a new YoutubeClient configured with the stealth HTTP pipeline.
    /// </summary>
    public static YoutubeClient CreateClient() => new(_sharedHttpClient);

    /// <summary>
    /// Returns the underlying configured HttpClient.
    /// </summary>
    public static HttpClient SharedHttpClient => _sharedHttpClient;

    private const string IosUserAgent = "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)";

    public static string GetYouTubeUserAgentForUrl(string? url)
    {
        if (!string.IsNullOrEmpty(url))
        {
            if (url.Contains("c=IOS", StringComparison.OrdinalIgnoreCase))
                return IosUserAgent;
            if (url.Contains("c=VISIONOS", StringComparison.OrdinalIgnoreCase))
                return "com.google.ios.youtube/20.10.4 (Apple Vision Pro; U; CPU visionOS 2_0 like Mac OS X;)";
            if (url.Contains("c=ANDROID_VR", StringComparison.OrdinalIgnoreCase))
                return "com.google.android.apps.youtube.vr.oculus/1.60.19 (Linux; U; Android 12; Quest 3 Build/SQ3A.220605.009.A1) gzip";
            if (url.Contains("c=ANDROID", StringComparison.OrdinalIgnoreCase))
                return "com.google.android.youtube/19.44.38 (Linux; U; Android 14; en_US) gzip";
        }
        return "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";
    }

    /// <summary>
    /// Resolves a YouTube StreamManifest using YoutubeExplode first, and falls back to
    /// InnerTube IOS (/youtubei/v1/player) when YouTube rotates base.js cipher or returns 403.
    /// </summary>
    public static async Task<StreamManifest> GetManifestWithIosFallbackAsync(
        YoutubeClient client,
        string videoId,
        CancellationToken ct = default)
    {
        try
        {
            return await client.Videos.Streams.GetManifestAsync(videoId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   (ex.Message.Contains("cipher", StringComparison.OrdinalIgnoreCase) ||
                                    ex.Message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                                    ex is HttpRequestException))
        {
            var iosManifest = await TryResolveIosManifestAsync(videoId, ct);
            if (iosManifest != null && iosManifest.Streams.Count > 0)
            {
                return iosManifest;
            }
            throw;
        }
    }

    public static async Task<StreamManifest?> TryResolveIosManifestAsync(string videoId, CancellationToken ct = default)
    {
        try
        {
            var payload = new
            {
                context = new
                {
                    client = new
                    {
                        clientName = "IOS",
                        clientVersion = "20.10.4",
                        deviceMake = "Apple",
                        deviceModel = "iPhone16,2",
                        osName = "iPhone",
                        osVersion = "18.3.2.22D82",
                        hl = "en",
                        gl = "US"
                    }
                },
                videoId,
                contentCheckOk = true,
                racyCheckOk = true
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", IosUserAgent);
            req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", "5");
            req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", "20.10.4");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");

            using var res = await _sharedHttpClient.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            string json = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("playabilityStatus", out var ps) &&
                ps.TryGetProperty("status", out var statusEl) &&
                !string.Equals(statusEl.GetString(), "OK", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!root.TryGetProperty("streamingData", out var sd)) return null;

            var streams = new List<IStreamInfo>();
            void ParseArray(string propName)
            {
                if (!sd.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                foreach (var fmt in arr.EnumerateArray())
                {
                    if (!fmt.TryGetProperty("url", out var urlEl)) continue;
                    string? url = urlEl.GetString();
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    string mime = fmt.TryGetProperty("mimeType", out var mEl) ? (mEl.GetString() ?? "") : "";
                    long bitrateBps = fmt.TryGetProperty("bitrate", out var bEl) && bEl.TryGetInt64(out var bVal) ? bVal : 128000;
                    long contentLen = 0;
                    if (fmt.TryGetProperty("contentLength", out var clEl))
                    {
                        if (clEl.ValueKind == JsonValueKind.String) long.TryParse(clEl.GetString(), out contentLen);
                        else if (clEl.ValueKind == JsonValueKind.Number) clEl.TryGetInt64(out contentLen);
                    }
                    if (contentLen <= 0 && fmt.TryGetProperty("approxDurationMs", out var durEl))
                    {
                        long durMs = 0;
                        if (durEl.ValueKind == JsonValueKind.String) long.TryParse(durEl.GetString(), out durMs);
                        else if (durEl.ValueKind == JsonValueKind.Number) durEl.TryGetInt64(out durMs);
                        if (durMs > 0) contentLen = Math.Max(1024, (bitrateBps / 8) * (durMs / 1000));
                    }

                    var container = mime.Contains("webm", StringComparison.OrdinalIgnoreCase) ? Container.WebM : Container.Mp4;
                    var codecsMatch = Regex.Match(mime, @"codecs=""([^""]+)""");
                    string codecs = codecsMatch.Success ? codecsMatch.Groups[1].Value : "";
                    var codecParts = codecs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                    int width = fmt.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : 0;
                    int height = fmt.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : 0;
                    int fps = fmt.TryGetProperty("fps", out var fEl) && fEl.TryGetInt32(out var fv) ? fv : 30;
                    string qLabel = fmt.TryGetProperty("qualityLabel", out var qEl) ? (qEl.GetString() ?? $"{height}p") : $"{height}p";

                    if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && height > 0 && codecParts.Length < 2)
                    {
                        var vq = new VideoQuality(qLabel, height, fps);
                        var resSize = new Resolution(width > 0 ? width : (int)Math.Round(height * 16.0 / 9.0), height);
                        streams.Add(new VideoOnlyStreamInfo(
                            url, container, new FileSize(contentLen), new Bitrate(bitrateBps),
                            codecParts.Length > 0 ? codecParts[0] : "avc1", vq, resSize));
                    }
                    else if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        streams.Add(new AudioOnlyStreamInfo(
                            url, container, new FileSize(contentLen), new Bitrate(bitrateBps),
                            codecParts.Length > 0 ? codecParts[0] : "mp4a", null, null));
                    }
                }
            }

            ParseArray("formats");
            ParseArray("adaptiveFormats");

            return streams.Count > 0 ? new StreamManifest(streams) : null;
        }
        catch
        {
            return null;
        }
    }
}
