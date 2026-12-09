using System.Text.Json;
using System.Text.RegularExpressions;
using SaveZonix.Core;

namespace Zonix.Core.Extractors;

public class PixelflixExtractor : IVideoExtractor
{
    private readonly HttpClient _httpClient;

    public string Name => "Pixelflix";
    public int Priority => 80;

    public PixelflixExtractor(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public bool CanHandle(Uri uri)
    {
        if (uri == null) return false;
        return uri.Host.Equals("pixelflix.cc", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".pixelflix.cc", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StreamAnalysisResult> ExtractAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var targetUri))
        {
            throw new InvalidOperationException("Invalid Pixelflix URL.");
        }

        var result = new StreamAnalysisResult
        {
            Title = "Pixelflix Video Stream",
            Platform = "Pixelflix"
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Referer", "https://pixelflix.cc/");

            using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            pageCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var resp = await _httpClient.SendAsync(req, pageCts.Token);
            string html = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(pageCts.Token) : string.Empty;

            // 1. Extract Title
            string rawTitle = "Pixelflix Video Stream";
            var titleMatch = Regex.Match(html, @"<title>([^<]+)</title>", RegexOptions.IgnoreCase);
            if (titleMatch.Success && !titleMatch.Groups[1].Value.Contains("404"))
            {
                rawTitle = titleMatch.Groups[1].Value.Replace(" - Pixelflix", "").Replace(" — PixelFlix", "").Trim();
            }
            else
            {
                var altTitleMatch = Regex.Match(html, @"(?:Watch\s+)?([^""<]+?)\s*[-—–|]\s*PixelFlix", RegexOptions.IgnoreCase);
                if (altTitleMatch.Success)
                {
                    rawTitle = altTitleMatch.Groups[1].Value.Trim();
                }
            }

            result.Title = MediaHelper.FormatEpisodeTitle(rawTitle, url);

            // 2. Extract Thumbnail
            var thumbMatch = Regex.Match(html, @"(https:\/\/image\.tmdb\.org\/t\/p\/[^\s""'<>]+?\.(?:jpg|png|webp))", RegexOptions.IgnoreCase);
            if (thumbMatch.Success)
            {
                result.ThumbnailUrl = thumbMatch.Groups[1].Value;
            }
            else
            {
                var altThumb = Regex.Match(html, @"(?:poster|thumbnail|image)[""']?\s*[:=]\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (altThumb.Success)
                {
                    result.ThumbnailUrl = altThumb.Groups[1].Value;
                }
            }

            // 3. Embed stream resolver for TV & Movies
            var pfMatch = Regex.Match(url, @"pixelflix\.cc/(?:watch|title)/(tv|movie)/(\d+)", RegexOptions.IgnoreCase);
            if (pfMatch.Success)
            {
                string type = pfMatch.Groups[1].Value.ToLowerInvariant();
                string tmdbId = pfMatch.Groups[2].Value;

                var queryParams = System.Web.HttpUtility.ParseQueryString(targetUri.Query);
                string season = queryParams["season"] ?? queryParams["s"] ?? "1";
                string episode = queryParams["episode"] ?? queryParams["ep"] ?? queryParams["e"] ?? "1";

                int sNum = int.TryParse(season, out int sVal) ? sVal : 1;
                int eNum = int.TryParse(episode, out int eVal) ? eVal : 1;

                if (type == "tv")
                {
                    result.Description = $"Season {sNum}, Episode {eNum}";
                }

                var extractApis = type == "tv"
                    ? new[]
                    {
                        $"https://embed.reelsdownload.online/api/cinemaos-extract?type=tv&tmdb_id={tmdbId}&season={sNum}&episode={eNum}",
                        $"https://embed.reelsdownload.online/api/redflix-extract?type=tv&tmdb_id={tmdbId}&season={sNum}&episode={eNum}",
                        $"https://embed.reelsdownload.online/api/vidxgo-extract?type=tv&tmdb_id={tmdbId}&season={sNum}&episode={eNum}",
                        $"https://embed.reelsdownload.online/api/rive-extract?type=tv&tmdb_id={tmdbId}&season={sNum}&episode={eNum}"
                    }
                    : new[]
                    {
                        $"https://embed.reelsdownload.online/api/cinemaos-extract?type=movie&tmdb_id={tmdbId}",
                        $"https://embed.reelsdownload.online/api/redflix-extract?type=movie&tmdb_id={tmdbId}",
                        $"https://embed.reelsdownload.online/api/vidxgo-extract?type=movie&tmdb_id={tmdbId}",
                        $"https://embed.reelsdownload.online/api/rive-extract?type=movie&tmdb_id={tmdbId}"
                    };

                string? embedKey = Environment.GetEnvironmentVariable("REELSDOWNLOAD_EMBED_KEY");
                string refererBase = type == "tv"
                    ? $"https://embed.reelsdownload.online/player/{tmdbId}/{sNum}/{eNum}"
                    : $"https://embed.reelsdownload.online/player/{tmdbId}";
                string referer = !string.IsNullOrWhiteSpace(embedKey)
                    ? $"{refererBase}?key={Uri.EscapeDataString(embedKey)}"
                    : refererBase;

                foreach (var api in extractApis)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        using var apiReq = new HttpRequestMessage(HttpMethod.Get, api);
                        apiReq.Headers.TryAddWithoutValidation("Referer", referer);
                        apiReq.Headers.TryAddWithoutValidation("Origin", "https://embed.reelsdownload.online");
                        apiReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");

                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        cts.CancelAfter(TimeSpan.FromSeconds(8));
                        using var apiRes = await _httpClient.SendAsync(apiReq, cts.Token);
                        if (apiRes.IsSuccessStatusCode)
                        {
                            var jsonContent = await apiRes.Content.ReadAsStringAsync(cts.Token);
                            if (string.IsNullOrWhiteSpace(jsonContent)) continue;

                            var lines = jsonContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            var extractedStreams = new List<(string url, string quality, string type, string label)>();

                            foreach (var line in lines)
                            {
                                try
                                {
                                    using var doc = JsonDocument.Parse(line.Trim());
                                    var root = doc.RootElement;

                                    if (root.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object)
                                    {
                                        string? u = srcEl.TryGetProperty("url", out var uProp) ? uProp.GetString() : null;
                                        string q = srcEl.TryGetProperty("quality", out var qProp) ? (qProp.GetString() ?? "1080p") : "1080p";
                                        string t = srcEl.TryGetProperty("type", out var tProp) ? (tProp.GetString() ?? "") : "";
                                        string lbl = srcEl.TryGetProperty("label", out var lProp) ? (lProp.GetString() ?? "") : "";
                                        if (!string.IsNullOrEmpty(u)) extractedStreams.Add((u, q, t, lbl));
                                    }
                                    else if (root.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var s in sourcesEl.EnumerateArray())
                                        {
                                            string? u = s.TryGetProperty("url", out var uProp) ? uProp.GetString() : null;
                                            string q = s.TryGetProperty("quality", out var qProp) ? (qProp.GetString() ?? "1080p") : "1080p";
                                            string t = s.TryGetProperty("type", out var tProp) ? (tProp.GetString() ?? "") : "";
                                            string lbl = s.TryGetProperty("label", out var lProp) ? (lProp.GetString() ?? "") : "";
                                            if (!string.IsNullOrEmpty(u)) extractedStreams.Add((u, q, t, lbl));
                                        }
                                    }
                                    else if (root.TryGetProperty("url", out var directUrlProp) && directUrlProp.ValueKind == JsonValueKind.String)
                                    {
                                        string? u = directUrlProp.GetString();
                                        if (!string.IsNullOrEmpty(u)) extractedStreams.Add((u, "1080p", "direct", "Direct Stream"));
                                    }
                                }
                                catch { }
                            }

                            if (extractedStreams.Count > 0)
                            {
                                var dashStream = extractedStreams.FirstOrDefault(s => s.type.Equals("dash", StringComparison.OrdinalIgnoreCase) || s.url.Contains(".mpd", StringComparison.OrdinalIgnoreCase));
                                var mp4Streams = extractedStreams.Where(s => s.url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)).ToList();
                                var hlsStreams = extractedStreams.Where(s => s.url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)).ToList();

                                if (!string.IsNullOrEmpty(dashStream.url))
                                {
                                    result.IsDirectMediaFile = false;
                                    result.Qualities.Add(new StreamQuality
                                    {
                                        Resolution = "Adaptive Stream (DASH)",
                                        Url = dashStream.url,
                                        IsDirectFile = false,
                                        Bandwidth = 4500000
                                    });
                                }

                                foreach (var hls in hlsStreams)
                                {
                                    string resLabel = string.IsNullOrWhiteSpace(hls.quality) ? "1080p FHD (HLS)" : $"{hls.quality} (HLS)";
                                    if (!result.Qualities.Any(q => q.Url == hls.url))
                                    {
                                        result.Qualities.Add(new StreamQuality
                                        {
                                            Resolution = resLabel,
                                            Url = hls.url,
                                            IsDirectFile = false,
                                            Bandwidth = 3500000
                                        });
                                    }
                                }

                                foreach (var mp4 in mp4Streams)
                                {
                                    string resLabel = string.IsNullOrWhiteSpace(mp4.quality) ? "1080p (MP4)" : $"{mp4.quality} {mp4.label} (MP4)".Trim();
                                    if (!result.Qualities.Any(q => q.Url == mp4.url))
                                    {
                                        result.Qualities.Add(new StreamQuality
                                        {
                                            Resolution = resLabel,
                                            Url = mp4.url,
                                            IsDirectFile = true,
                                            Bandwidth = 4500000
                                        });
                                    }
                                }

                                if (result.Qualities.Count > 0)
                                {
                                    result.RequiresBrowserContext = false;
                                    result.StatusMessage = "Stream ready for instant high-speed download.";
                                    return result;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch { }
                }
            }

            // 4. Search for direct HLS stream (.m3u8) or MP4 sources in player configs
            var m3u8Match = Regex.Match(html, @"[""'](https?://[^""']+\.m3u8[^""']*)[""']", RegexOptions.IgnoreCase);
            if (m3u8Match.Success)
            {
                string streamUrl = UnescapeMatchedUrl(m3u8Match.Groups[1].Value);
                result.Qualities.Add(new StreamQuality
                {
                    Resolution = "1080p FHD (HLS)",
                    Url = streamUrl,
                    IsDirectFile = false,
                    Bandwidth = 4500000
                });
                return result;
            }

            var mp4Match = Regex.Match(html, @"[""'](https?://[^""']+\.mp4[^""']*)[""']", RegexOptions.IgnoreCase);
            if (mp4Match.Success)
            {
                string streamUrl = UnescapeMatchedUrl(mp4Match.Groups[1].Value);
                result.IsDirectMediaFile = true;
                result.Qualities.Add(new StreamQuality
                {
                    Resolution = "1080p FHD (Direct MP4)",
                    Url = streamUrl,
                    IsDirectFile = true,
                    Bandwidth = 4500000
                });
                return result;
            }

            result.RequiresBrowserContext = true;
            result.StatusMessage = "Pixelflix loads streams via client-side player tokens. Play the video in browser and use the SaveZonix Extension.";
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Pixelflix Extractor] Error: {ex.Message}");
            result.RequiresBrowserContext = true;
            result.StatusMessage = "Pixelflix stream requires browser player context. Please use the SaveZonix Extension.";
            return result;
        }
    }

    private static string UnescapeMatchedUrl(string raw) =>
        System.Net.WebUtility.HtmlDecode(raw)
            .Replace("\\/", "/")
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Trim();
}
