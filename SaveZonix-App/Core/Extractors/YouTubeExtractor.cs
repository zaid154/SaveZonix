using System.Text.Json;
using System.Text.RegularExpressions;
using YoutubeExplode;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Videos.Streams;

namespace Zonix.Core.Extractors;

public class YouTubeExtractor : IVideoExtractor
{
    private readonly HttpClient _httpClient;
    private readonly YoutubeClient _youtubeClient = YouTubeClientFactory.SharedClient;

    public string Name => "YouTube";
    public int Priority => 100;

    public YouTubeExtractor(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public bool CanHandle(Uri uri)
    {
        if (uri == null) return false;
        string h = uri.Host;
        return h.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
               || h.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
               || h.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
               || h.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || h.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StreamAnalysisResult> ExtractAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        string normalizedUrl = ExtractorDispatcher.NormalizeTargetUrl(url);
        var result = new StreamAnalysisResult
        {
            Title = "YouTube Video",
            Platform = "YouTube"
        };

        const int maxRetries = 2;
        Exception? lastException = null;

        var vMatch = Regex.Match(normalizedUrl, @"(?:v=|youtu\.be\/|embed\/|shorts\/|live\/|\/v\/)([a-zA-Z0-9_-]{11})", RegexOptions.IgnoreCase);
        string videoId = vMatch.Success ? vMatch.Groups[1].Value : string.Empty;
        string cleanYtUrl = !string.IsNullOrEmpty(videoId)
            ? $"https://www.youtube.com/watch?v={videoId}"
            : normalizedUrl;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Console.WriteLine($"[YouTube Extractor] Attempt {attempt + 1}/{maxRetries + 1}: Extracting video: {cleanYtUrl}");

                var video = await _youtubeClient.Videos.GetAsync(cleanYtUrl, cancellationToken);
                var streamManifest = await _youtubeClient.Videos.Streams.GetManifestAsync(video.Id, cancellationToken);

                result.Title = video.Title;
                result.Description = video.Description;
                result.DurationSeconds = (int)(video.Duration?.TotalSeconds ?? 0);
                result.ThumbnailUrl = video.Thumbnails
                    .OrderByDescending(t => t.Resolution.Area)
                    .FirstOrDefault()?.Url
                    ?? $"https://i.ytimg.com/vi/{video.Id}/hqdefault.jpg";
                result.Platform = "YouTube";

                var audioOnly = streamManifest.GetAudioOnlyStreams().ToList();
                var bestMp4Audio = audioOnly
                    .Where(a => a.Container == Container.Mp4)
                    .OrderByDescending(a => a.Bitrate)
                    .FirstOrDefault();
                var bestAnyAudio = audioOnly
                    .OrderByDescending(a => a.Bitrate)
                    .FirstOrDefault();

                var allStreams = streamManifest.GetVideoStreams()
                    .OrderByDescending(s => s.VideoQuality.MaxHeight)
                    .ThenByDescending(s => s.Bitrate)
                    .ThenByDescending(s => s.Container == Container.Mp4 ? 1 : 0)
                    .GroupBy(s => s.VideoQuality.MaxHeight > 0 ? s.VideoQuality.MaxHeight.ToString() : s.VideoQuality.Label)
                    .Select(g => g.First())
                    .ToList();

                foreach (var stream in allStreams)
                {
                    bool isMuxed = stream is MuxedStreamInfo;
                    var matchingAudio = isMuxed
                        ? null
                        : (bestMp4Audio ?? bestAnyAudio);

                    long videoBytes = stream.Size.Bytes;
                    long audioBytes = isMuxed ? 0 : (matchingAudio?.Size.Bytes ?? 0);
                    long totalBytes = videoBytes + audioBytes;
                    string normVCodec = SaveZonix.Core.MediaHelper.NormalizeVideoCodecName(stream.VideoCodec);
                    string audioCodecTag = isMuxed
                        ? "AAC"
                        : (matchingAudio?.Container == Container.Mp4 ? "AAC" : "AAC (256k)");

                    result.Qualities.Add(new StreamQuality
                    {
                        Resolution = $"{stream.VideoQuality.Label}",
                        Codecs = $"{normVCodec} / {audioCodecTag}",
                        Container = stream.Container.Name,
                        Url = stream.Url,
                        AudioUrl = isMuxed ? string.Empty : (matchingAudio?.Url ?? string.Empty),
                        IsDirectFile = true,
                        DurationSeconds = result.DurationSeconds,
                        Bandwidth = stream.Bitrate.BitsPerSecond + (isMuxed ? 0 : (matchingAudio?.Bitrate.BitsPerSecond ?? 0)),
                        DirectContentLengthBytes = totalBytes
                    });
                }

                var selectedTopAudio = bestMp4Audio ?? bestAnyAudio;
                if (selectedTopAudio != null)
                {
                    result.Qualities.Add(new StreamQuality
                    {
                        Resolution = "Audio Only (HQ M4A)",
                        Url = selectedTopAudio.Url,
                        AudioUrl = string.Empty,
                        IsDirectFile = true,
                        DurationSeconds = result.DurationSeconds,
                        Bandwidth = selectedTopAudio.Bitrate.BitsPerSecond,
                        DirectContentLengthBytes = selectedTopAudio.Size.Bytes
                    });
                }

                if (result.Qualities.Count > 0)
                {
                    int GetResHeight(string res)
                    {
                        var m = Regex.Match(res ?? string.Empty, @"\d+");
                        return m.Success && int.TryParse(m.Value, out var h) ? h : 0;
                    }

                    result.Qualities = result.Qualities
                        .OrderByDescending(q => GetResHeight(q.Resolution))
                        .ThenByDescending(q => q.Bandwidth)
                        .ToList();

                    Console.WriteLine($"[YouTube Extractor] SUCCESS: Extracted {result.Qualities.Count} quality options (Top: {result.Qualities[0].Resolution})");
                    return result;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (VideoUnavailableException ex)
            {
                lastException = ex;
                Console.WriteLine($"[YouTube Extractor] Permanent video unavailability: {ex.Message}");
                break;
            }
            catch (VideoUnplayableException ex)
            {
                lastException = ex;
                Console.WriteLine($"[YouTube Extractor] Permanent unplayable stream: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Console.WriteLine($"[YouTube Extractor] Attempt {attempt + 1} failed: {ex.GetType().Name} - {ex.Message}");

                if (attempt < maxRetries)
                {
                    await Task.Delay((int)Math.Pow(2, attempt) * 1000, cancellationToken);
                    continue;
                }
            }
        }

        Console.WriteLine("[YouTube Extractor] Extraction attempts failed. Trying oEmbed fallback...");

        try
        {
            return await ExtractYouTubeFallbackAsync(cleanYtUrl, result, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fallbackEx)
        {
            Console.WriteLine($"[YouTube Extractor] Fallback also failed: {fallbackEx.Message}");
            throw new Exception($"Unable to extract YouTube video: {lastException?.Message ?? fallbackEx.Message}");
        }
    }

    private async Task<StreamAnalysisResult> ExtractYouTubeFallbackAsync(string url, StreamAnalysisResult result, CancellationToken ct)
    {
        Console.WriteLine("[YouTube Extractor] Using oEmbed fallback method...");

        try
        {
            var oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(url)}&format=json";

            using var req = new HttpRequestMessage(HttpMethod.Get, oembedUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");

            using var resp = await _httpClient.SendAsync(req, ct);

            if (resp.IsSuccessStatusCode)
            {
                var oembedRes = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(oembedRes);

                if (doc.RootElement.TryGetProperty("title", out var tProp))
                    result.Title = tProp.GetString() ?? result.Title;
                if (doc.RootElement.TryGetProperty("author_name", out var aProp))
                    result.Platform = $"YouTube • {aProp.GetString()}";
                if (doc.RootElement.TryGetProperty("thumbnail_url", out var thProp))
                    result.ThumbnailUrl = thProp.GetString() ?? result.ThumbnailUrl;

                result.RequiresBrowserContext = true;
                result.StatusMessage = "This video is restricted or rate-limited by YouTube for automated clients. Please use the SaveZonix Browser Extension for instant high-speed capture.";

                return result;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.WriteLine($"[YouTube Extractor] oEmbed fallback failed: {ex.Message}");
        }

        throw new Exception("Unable to extract YouTube video. Please verify the URL and ensure the video is not private, age-restricted, or deleted.");
    }
}
