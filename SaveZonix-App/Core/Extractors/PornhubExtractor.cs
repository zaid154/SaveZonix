using System.Text.RegularExpressions;
using System.Net;

namespace Zonix.Core.Extractors;

public class PornhubExtractor : IVideoExtractor
{
    private readonly M3U8Parser _parser;

    public string Name => "Pornhub";
    public int Priority => 60; // Higher than OtherSites (0)

    public PornhubExtractor(HttpClient _, M3U8Parser parser)
    {
        _parser = parser;
    }

    public bool CanHandle(Uri uri)
    {
        if (uri == null) return false;
        string host = uri.Host;
        return host.Equals("pornhub.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".pornhub.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("pornhub.org", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".pornhub.org", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("phncdn.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".phncdn.com", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StreamAnalysisResult> ExtractAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Invalid Pornhub URL.");
        }

        Console.WriteLine($"[Pornhub Extractor] Extracting stream for: {url}");
        var result = new StreamAnalysisResult
        {
            Platform = "Pornhub",
            RequiresBrowserContext = false
        };

        string targetMasterUrl = url;

        if (!url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            string? html = null;
            try
            {
                var (content, _, _) = await _parser.FetchContentWithNegotiationAsync(url, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content) && content.Length > 200)
                {
                    html = content;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }

            if (string.IsNullOrWhiteSpace(html))
            {
                html = await M3U8Parser.FetchHtmlWithCurlAsync(url, uri);
            }

            if (string.IsNullOrWhiteSpace(html))
            {
                throw new Exception("Unable to load Pornhub webpage. Please ensure internet access or copy the direct stream URL.");
            }

            _parser.ExtractMetadataFromHtml(html, result);

            if (result.DurationSeconds == 0)
            {
                var durMatch = Regex.Match(html, @"[""']video_duration[""']\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                if (!durMatch.Success) durMatch = Regex.Match(html, @"[""']videoDuration[""']\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                if (durMatch.Success && int.TryParse(durMatch.Groups[1].Value, out var phDur))
                {
                    result.DurationSeconds = phDur;
                }
            }

            if (string.IsNullOrEmpty(result.ThumbnailUrl))
            {
                var posterMatch = Regex.Match(html, @"[""']posterUrl[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (posterMatch.Success)
                {
                    result.ThumbnailUrl = posterMatch.Groups[1].Value.Replace("\\/", "/");
                }
            }

            // Balanced JSON extraction (supports nested quality arrays like "quality": [1080, 720])
            string? mediaDefJson = M3U8Parser.ExtractBalancedJsonBlock(html, "mediaDefinitions", '[', ']');
            if (!string.IsNullOrEmpty(mediaDefJson))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(mediaDefJson);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("videoUrl", out var vUrlProp) && !string.IsNullOrWhiteSpace(vUrlProp.GetString()))
                        {
                            string vUrl = vUrlProp.GetString()!.Replace("\\/", "/");
                            if (string.IsNullOrWhiteSpace(vUrl) || vUrl.Contains("/video/get_media", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string qualityStr = "";
                            if (el.TryGetProperty("quality", out var qProp))
                            {
                                qualityStr = qProp.ValueKind == System.Text.Json.JsonValueKind.Array
                                    ? ""
                                    : qProp.ToString();
                            }

                            int height = el.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var h) ? h : 0;
                            int width = el.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out var w) ? w : 0;
                            if (height == 0 && int.TryParse(qualityStr, out var parsedH)) height = parsedH;

                            string res = (width > 0 && height > 0) ? $"{width}x{height}" : (height > 0 ? $"{height}p" : "Adaptive");

                            long bw = 0;
                            var kMatch = Regex.Match(vUrl, @"_(\d+)K_", RegexOptions.IgnoreCase);
                            if (kMatch.Success && long.TryParse(kMatch.Groups[1].Value, out var kbps))
                            {
                                bw = kbps * 1000L;
                            }
                            else
                            {
                                bw = height >= 2160 ? 14000000L :
                                     height >= 1440 ? 8000000L :
                                     height >= 1080 ? 4000000L :
                                     height >= 720  ? 2200000L :
                                     height >= 480  ? 1200000L :
                                     height >= 360  ? 750000L : 450000L;
                            }

                            result.Qualities.Add(new StreamQuality
                            {
                                Resolution = res,
                                Bandwidth = bw,
                                Url = vUrl,
                                IsDirectFile = !vUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase),
                                DurationSeconds = result.DurationSeconds
                            });
                        }
                    }
                }
                catch { }
            }

            if (result.Qualities.Count > 0)
            {
                result.Qualities = result.Qualities
                    .OrderByDescending(q =>
                    {
                        var m = Regex.Match(q.Resolution, @"(\d+)x(\d+)");
                        if (m.Success && int.TryParse(m.Groups[2].Value, out var rh)) return rh;
                        var hm = Regex.Match(q.Resolution, @"\d+");
                        return hm.Success && int.TryParse(hm.Value, out var sh) ? sh : 0;
                    })
                    .ThenByDescending(q => q.Bandwidth)
                    .ToList();
                targetMasterUrl = result.Qualities[0].Url;
            }
            else
            {
                var masterMatch = Regex.Match(html, @"[""']videoUrl[""']\s*:\s*[""']([^""']*master\.m3u8[^""']*)[""']", RegexOptions.IgnoreCase);
                if (masterMatch.Success)
                {
                    targetMasterUrl = masterMatch.Groups[1].Value.Replace("\\/", "/");
                }
                else
                {
                    foreach (Match anyVideoMatch in Regex.Matches(html, @"[""']videoUrl[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
                    {
                        string cand = anyVideoMatch.Groups[1].Value.Replace("\\/", "/");
                        if (!cand.Contains("/video/get_media", StringComparison.OrdinalIgnoreCase) &&
                            (cand.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || cand.Contains(".mp4", StringComparison.OrdinalIgnoreCase)))
                        {
                            targetMasterUrl = cand;
                            break;
                        }
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(targetMasterUrl) || !Uri.TryCreate(targetMasterUrl, UriKind.Absolute, out var masterUri))
        {
            throw new Exception("Could not find a valid video stream in this Pornhub video.");
        }

        string? masterContent = await M3U8Parser.FetchHtmlWithCurlAsync(targetMasterUrl, masterUri);
        if (string.IsNullOrWhiteSpace(masterContent))
        {
            try
            {
                var (c, _, _) = await _parser.FetchContentWithNegotiationAsync(targetMasterUrl, cancellationToken);
                masterContent = c;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(masterContent))
        {
            throw new Exception("Failed to fetch stream playlist from CDN. The stream token may have expired. Please retry.");
        }

        if (masterContent.Contains("#EXT-X-STREAM-INF"))
        {
            result.IsMaster = true;
            var parsedSubQualities = M3U8Parser.ParseMasterPlaylistStatic(masterContent, masterUri);
            if (parsedSubQualities.Count > 0)
            {
                result.Qualities = parsedSubQualities;
            }

            foreach (var q in result.Qualities)
            {
                q.IsDirectFile = false;
                if (result.DurationSeconds > 0) q.DurationSeconds = result.DurationSeconds;
            }

            string bestSubUrl = parsedSubQualities.Count > 0 ? parsedSubQualities[0].Url : targetMasterUrl;
            if (Uri.TryCreate(bestSubUrl, UriKind.Absolute, out var subUri))
            {
                string? subContent = await M3U8Parser.FetchHtmlWithCurlAsync(bestSubUrl, subUri);
                if (!string.IsNullOrWhiteSpace(subContent))
                {
                    var (segments, duration) = M3U8Parser.ParseMediaPlaylistWithDurationStatic(subContent, subUri);
                    result.SegmentUrls = segments;
                    result.TotalSegments = segments.Count;
                    if (duration > 0 && result.DurationSeconds == 0)
                    {
                        result.DurationSeconds = duration;
                    }
                }
            }

            result.IsDirectMediaFile = false;
            return result;
        }
        else if (masterContent.Contains("#EXTM3U") || masterContent.Contains("#EXTINF"))
        {
            result.IsMaster = false;
            var (segments, duration) = M3U8Parser.ParseMediaPlaylistWithDurationStatic(masterContent, masterUri);
            result.SegmentUrls = segments;
            result.TotalSegments = segments.Count;
            if (duration > 0 && result.DurationSeconds == 0)
            {
                result.DurationSeconds = duration;
            }
            result.IsDirectMediaFile = false;
            return result;
        }

        throw new Exception("Unknown Pornhub stream response format.");
    }
}
