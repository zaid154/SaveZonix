using System.Net;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SaveZonix.Core;
using Zonix.Core.Engines;
using Zonix.Core.Extractors;

namespace Zonix.Core;

public class M3U8Parser
{
    private const int MaxParseDepth = 4;
    private readonly HttpClient _httpClient;
    private readonly ExtractorDispatcher _dispatcher;

    public M3U8Parser(HttpClient httpClient)
    {
        _httpClient = httpClient;

        var extractors = new List<IVideoExtractor>
        {
            new YouTubeExtractor(httpClient),
            new InstagramExtractor(httpClient),
            new PixelflixExtractor(httpClient),
            new PornhubExtractor(httpClient, this),
            new OtherSitesExtractor(this)
        };
        _dispatcher = new ExtractorDispatcher(extractors);
    }

    public async Task<StreamAnalysisResult> ParseAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default)
    {
        string normalized = ExtractorDispatcher.NormalizeTargetUrl(url);
        var res = await _dispatcher.DispatchAsync(normalized, retryCount, cancellationToken);
        if (res != null && !string.IsNullOrWhiteSpace(res.Title))
        {
            res.Title = MediaHelper.FormatEpisodeTitle(res.Title, normalized);
        }
        return res!;
    }

    public Task<StreamAnalysisResult> ParseInternalAsync(string url, int retryCount = 0, CancellationToken cancellationToken = default) =>
        ParseInternalRecursiveAsync(url, retryCount, depth: 0, visited: new HashSet<string>(StringComparer.OrdinalIgnoreCase), skipDirectCheck: false, cancellationToken);

    private async Task<StreamAnalysisResult> ParseInternalRecursiveAsync(
        string url,
        int retryCount,
        int depth,
        HashSet<string> visited,
        bool skipDirectCheck,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Uri.TryCreate(url, UriKind.Absolute, out var targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Invalid or unsupported media URL.");
        }

        if (depth > MaxParseDepth)
        {
            throw new InvalidOperationException("Maximum stream resolution depth exceeded while resolving redirects/embeds.");
        }

        string visitKey = $"{url}|direct:{!skipDirectCheck}";
        if (!visited.Add(visitKey))
        {
            throw new InvalidOperationException("Cyclic stream manifest reference detected.");
        }

        var result = new StreamAnalysisResult
        {
            Title = GetSmartFallbackTitle(targetUri),
            Platform = DetectPlatformName(targetUri)
        };

        // 1. Direct video file extension check (.mp4, .webm, .m4v)
        if (!skipDirectCheck && (IsDirectMediaExtension(targetUri) || IsKnownProgressiveMediaUri(targetUri)))
        {
            return await AnalyzeDirectMediaUrlAsync(url, result, depth, visited, retryCount, cancellationToken);
        }

        // 2. Fetch Content with declarative header negotiation & streamed header check
        var (content, finalUri, contentType) = await FetchContentWithNegotiationAsync(url, cancellationToken);

        if (content == "__DIRECT_VIDEO__" ||
            contentType.Contains("video/mp4", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("video/webm", StringComparison.OrdinalIgnoreCase) ||
            contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            return await AnalyzeDirectMediaUrlAsync(finalUri.ToString(), result, depth, visited, retryCount, cancellationToken);
        }

        // 3. HTML Webpage Analysis
        if (content.Contains("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("<head", StringComparison.OrdinalIgnoreCase))
        {
            ExtractMetadataFromHtml(content, result);
            var (detectedMasterUrl, detectedQualities) = await ExtractStreamsFromHtmlAsync(content, finalUri, depth, visited, cancellationToken);

            if (!string.IsNullOrEmpty(detectedMasterUrl))
            {
                try
                {
                    var innerResult = await ParseInternalRecursiveAsync(detectedMasterUrl, 0, depth + 1, visited, skipDirectCheck: false, cancellationToken);
                    if (string.IsNullOrEmpty(innerResult.ThumbnailUrl)) innerResult.ThumbnailUrl = result.ThumbnailUrl;
                    if (!string.IsNullOrEmpty(result.Title) && result.Title != "High-Definition Video Stream" && !result.Title.EndsWith("Video Stream"))
                    {
                        innerResult.Title = result.Title;
                    }
                    if (!string.IsNullOrEmpty(result.Description)) innerResult.Description = result.Description;
                    if (innerResult.DurationSeconds == 0) innerResult.DurationSeconds = result.DurationSeconds;
                    innerResult.Platform = result.Platform;

                    if (innerResult.Qualities.Count > 0)
                    {
                        foreach (var q in innerResult.Qualities)
                        {
                            q.DurationSeconds = innerResult.DurationSeconds;
                            if (q.DirectContentLengthBytes > 0 && innerResult.DurationSeconds > 0)
                            {
                                q.Bandwidth = (long)((q.DirectContentLengthBytes * 8.0) / innerResult.DurationSeconds);
                            }
                        }
                    }
                    else if (detectedQualities.Count > 0)
                    {
                        innerResult.Qualities = detectedQualities;
                        foreach (var q in innerResult.Qualities)
                        {
                            q.DurationSeconds = innerResult.DurationSeconds;
                            if (q.DirectContentLengthBytes > 0 && innerResult.DurationSeconds > 0)
                            {
                                q.Bandwidth = (long)((q.DirectContentLengthBytes * 8.0) / innerResult.DurationSeconds);
                            }
                        }
                    }

                    return innerResult;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    if (detectedQualities.Count > 0)
                    {
                        result.Qualities = detectedQualities;
                        foreach (var q in result.Qualities)
                        {
                            q.DurationSeconds = result.DurationSeconds;
                        }
                        return result;
                    }

                    bool isM3u8Url = detectedMasterUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
                    string detectedResLabel = isM3u8Url
                        ? "Original Quality (HLS Stream)"
                        : await ProbeDirectStreamResolutionAsync(detectedMasterUrl, cancellationToken);
                    result.IsDirectMediaFile = !isM3u8Url && (detectedMasterUrl.Contains(".mp4") || detectedMasterUrl.Contains(".webm"));
                    result.Qualities.Add(new StreamQuality
                    {
                        Resolution = detectedResLabel,
                        Url = detectedMasterUrl,
                        IsDirectFile = result.IsDirectMediaFile,
                        DurationSeconds = result.DurationSeconds,
                        Bandwidth = 4500000
                    });
                    return result;
                }
            }
            else if (detectedQualities.Count > 0)
            {
                result.Qualities = detectedQualities;
                foreach (var q in result.Qualities)
                {
                    q.DurationSeconds = result.DurationSeconds;
                }
                return result;
            }
            else
            {
                // Tightened SPA heuristic (avoid substring collisions like "reaction"/"interact")
                bool isSpa = content.Contains("__NEXT_DATA__", StringComparison.Ordinal) ||
                             content.Contains("__NUXT__", StringComparison.Ordinal) ||
                             content.Contains("data-reactroot", StringComparison.OrdinalIgnoreCase) ||
                             content.Contains("react-dom", StringComparison.OrdinalIgnoreCase);

                if (retryCount < 1 && isSpa)
                {
                    await Task.Delay(1200 * (retryCount + 1), cancellationToken);
                    return await ParseInternalRecursiveAsync(url, retryCount + 1, depth, new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase), skipDirectCheck, cancellationToken);
                }

                if (content.Contains("__NEXT_DATA__", StringComparison.Ordinal) ||
                    targetUri.Host.Contains("pixelflix", StringComparison.OrdinalIgnoreCase))
                {
                    result.RequiresBrowserContext = true;
                    result.StatusMessage = "This streaming player loads dynamically via browser JavaScript. Please open the link in your browser and use the SaveZonix extension to download at full speed.";
                    throw new Exception(result.StatusMessage);
                }

                throw new Exception("Webpage URL detected, but could not auto-extract a video stream. Please ensure the stream is active or use the SaveZonix browser extension.");
            }
        }

        // 4. HLS Master Playlist
        if (content.Contains("#EXT-X-STREAM-INF"))
        {
            result.IsMaster = true;
            result.Qualities = ParseMasterPlaylist(content, finalUri);
            return result;
        }
        // 5. HLS Media Playlist
        else if (content.Contains("#EXTM3U") || content.Contains("#EXTINF"))
        {
            result.IsMaster = false;
            var (segments, duration) = ParseMediaPlaylistWithDuration(content, finalUri);
            result.SegmentUrls = segments;
            result.TotalSegments = segments.Count;
            result.DurationSeconds = duration;
            result.IsDirectMediaFile = false;

            bool hasEndList = content.Contains("#EXT-X-ENDLIST");
            result.IsLiveStream = !hasEndList;

            if (result.IsLiveStream && !string.IsNullOrEmpty(result.Platform) && !result.Platform.Contains("Live"))
            {
                result.Platform += " (Live Broadcast)";
            }

            if (result.Qualities.Count == 0)
            {
                var resMatch = Regex.Match(url, @"\/(\d+p)(?:\.hls|\.av1)?\.mp4\.m3u8", RegexOptions.IgnoreCase);
                if (resMatch.Success && (finalUri.Host.Contains("xhcdn") || finalUri.Host.Contains("xhpingcdn") || finalUri.Host.Contains("xhamster")))
                {
                    string currentLabel = resMatch.Groups[1].Value;
                    string[] targetTiers = { "1080p", "720p", "480p", "240p" };
                    foreach (var tier in targetTiers)
                    {
                        string siblingUrl = url.Replace($"/{currentLabel}", $"/{tier}");
                        if (!tier.Equals(currentLabel, StringComparison.OrdinalIgnoreCase) && !await ConfirmUrlExistsAsync(siblingUrl, cancellationToken))
                            continue;
                        int h = int.TryParse(tier.Replace("p", ""), out var ph) ? ph : 720;
                        result.Qualities.Add(new StreamQuality
                        {
                            Resolution = h >= 1080 ? $"{tier} Full HD" : (h >= 720 ? $"{tier} HD" : $"{tier} SD"),
                            Url = siblingUrl,
                            IsDirectFile = false,
                            DurationSeconds = duration,
                            Bandwidth = h * 7000L
                        });
                    }
                    result.Qualities = result.Qualities.OrderByDescending(q => q.Bandwidth).ToList();
                }

                if (result.Qualities.Count == 0)
                {
                    result.Qualities.Add(new StreamQuality
                    {
                        Resolution = result.IsLiveStream ? "🔴 Live Stream (Adaptive)" : "Original Quality (HLS Stream)",
                        Url = url,
                        IsDirectFile = false,
                        DurationSeconds = duration,
                        Bandwidth = 3500000
                    });
                }
            }

            return result;
        }
        else
        {
            result.IsDirectMediaFile = true;
            string probedRes = await ProbeDirectStreamResolutionAsync(url, cancellationToken);
            result.Qualities.Add(new StreamQuality
            {
                Resolution = probedRes,
                Url = url,
                IsDirectFile = true
            });
            return result;
        }
    }

    private async Task<bool> ConfirmUrlExistsAsync(string url, CancellationToken ct)
    {
        if (!StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false))
            return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static bool IsDirectMediaExtension(Uri uri)
    {
        string path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u8") || path.Contains(".m3u8/")) return false;

        return path.EndsWith(".mp4") || path.EndsWith(".webm") || path.EndsWith(".m4v") || path.EndsWith(".mkv") ||
               path.Contains(".mp4/") || path.Contains(".webm/") || path.Contains(".m4v/") ||
               path.Contains("/get_file/");
    }

    private static bool IsKnownProgressiveMediaUri(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        string path = uri.AbsolutePath.ToLowerInvariant();
        return (host.Contains("cdninstagram.com") || host.Contains("fbcdn.net")) &&
               (path.Contains("/o1/v/") || path.Contains("/v/t"));
    }

    private async Task<StreamAnalysisResult> AnalyzeDirectMediaUrlAsync(
        string url,
        StreamAnalysisResult result,
        int depth,
        HashSet<string> visited,
        int retryCount,
        CancellationToken ct)
    {
        result.IsMaster = false;
        result.IsDirectMediaFile = true;

        long length = 0;
        string responseContentType = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var mediaUri))
            throw new InvalidOperationException("Invalid media URL.");

        var candidateReferers = StreamSecurityHelper.GetCandidateReferers(mediaUri);
        if (candidateReferers.Count == 0) candidateReferers.Add(string.Empty);

        try
        {
            foreach (var refCandidate in candidateReferers)
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, mediaUri);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                if (!string.IsNullOrEmpty(refCandidate))
                {
                    req.Headers.TryAddWithoutValidation("Referer", refCandidate);
                    if (Uri.TryCreate(refCandidate, UriKind.Absolute, out var rUri))
                    {
                        req.Headers.TryAddWithoutValidation("Origin", $"{rUri.Scheme}://{rUri.Host}");
                    }
                }

                using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!res.IsSuccessStatusCode) continue;

                responseContentType = res.Content.Headers.ContentType?.MediaType ?? "";
                if (res.Content.Headers.ContentLength.HasValue && res.Content.Headers.ContentLength.Value > 0)
                {
                    length = res.Content.Headers.ContentLength.Value;
                }
                break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        bool looksLikeHls = responseContentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
                         || responseContentType.Contains("m3u", StringComparison.OrdinalIgnoreCase);

        // Read AT MOST 8 KB via ResponseHeadersRead to detect HLS playlists without buffering multi-GB video files
        if (!looksLikeHls && (length == 0 || length < 102400 || url.Contains("/get_file/", StringComparison.OrdinalIgnoreCase) || url.Contains("okxxx", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var peekReq = new HttpRequestMessage(HttpMethod.Get, mediaUri);
                peekReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                peekReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 8191);
                var referers = StreamSecurityHelper.GetCandidateReferers(mediaUri);
                if (referers.Count > 0 && !string.IsNullOrEmpty(referers[0]))
                    peekReq.Headers.TryAddWithoutValidation("Referer", referers[0]);

                using var peekRes = await _httpClient.SendAsync(peekReq, HttpCompletionOption.ResponseHeadersRead, ct);
                if (peekRes.IsSuccessStatusCode)
                {
                    var peekCt = peekRes.Content.Headers.ContentType?.MediaType ?? "";
                    if (peekCt.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                        peekCt.Contains("m3u", StringComparison.OrdinalIgnoreCase))
                    {
                        looksLikeHls = true;
                    }
                    else
                    {
                        await using var s = await peekRes.Content.ReadAsStreamAsync(ct);
                        byte[] buf = new byte[8192];
                        int n = await s.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                        string snippet = n > 0 ? System.Text.Encoding.UTF8.GetString(buf, 0, n) : string.Empty;
                        if (snippet.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                        {
                            looksLikeHls = true;
                        }
                    }

                    if (length == 0 && peekRes.Content.Headers.ContentRange?.Length is long crLen && crLen > 0)
                    {
                        length = crLen;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        if (looksLikeHls && depth < MaxParseDepth)
        {
            Console.WriteLine($"[M3U8Parser] Direct-media URL actually serves HLS playlist, re-parsing as HLS: {url}");
            result.IsDirectMediaFile = false;
            result.IsMaster = false;
            return await ParseInternalRecursiveAsync(url, retryCount, depth + 1, visited, skipDirectCheck: true, ct);
        }

        if (length == 0)
        {
            try
            {
                using var rangeReq = new HttpRequestMessage(HttpMethod.Get, mediaUri);
                rangeReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                rangeReq.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                var referers = StreamSecurityHelper.GetCandidateReferers(mediaUri);
                if (referers.Count > 0 && !string.IsNullOrEmpty(referers[0]))
                {
                    rangeReq.Headers.TryAddWithoutValidation("Referer", referers[0]);
                }

                using var rangeRes = await _httpClient.SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, ct);
                if (rangeRes.Content.Headers.ContentRange?.Length.HasValue == true && rangeRes.Content.Headers.ContentRange.Length.Value > 0)
                {
                    length = rangeRes.Content.Headers.ContentRange.Length.Value;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        if (length == 0 && result.ContentLengthBytes > 0)
        {
            length = result.ContentLengthBytes;
        }

        result.ContentLengthBytes = length;
        long calcBw = (length > 0 && result.DurationSeconds > 0)
            ? (long)((length * 8.0) / result.DurationSeconds)
            : ((length > 0) ? (long)((length * 8.0) / 1800.0) : 0);

        string probedResolutionLabel = await ProbeDirectStreamResolutionAsync(url, ct);

        result.Qualities = new List<StreamQuality>
        {
            new StreamQuality
            {
                Resolution = probedResolutionLabel,
                Url = url,
                DirectContentLengthBytes = length,
                DurationSeconds = result.DurationSeconds,
                Bandwidth = calcBw,
                IsDirectFile = true
            }
        };

        return result;
    }

    private static async Task<string> ProbeDirectStreamResolutionAsync(string url, CancellationToken ct)
    {
        // 1. Fast URL/filename resolution hint check
        var urlHint = Regex.Match(url, @"(?:^|[^0-9])(4320p|2160p|1440p|1080p|720p|480p|360p|240p|4k|8k)(?:[^0-9a-z]|$)", RegexOptions.IgnoreCase);
        if (urlHint.Success)
        {
            string h = urlHint.Groups[1].Value.ToLowerInvariant();
            if (h is "4320p" or "8k") return "4320p 8K Ultra HD (Direct Stream)";
            if (h is "2160p" or "4k") return "2160p 4K Ultra HD (Direct Stream)";
            if (h == "1440p") return "1440p 2K QHD (Direct Stream)";
            if (h == "1080p") return "1080p Full HD (Direct Stream)";
            if (h == "720p") return "720p HD (Direct Stream)";
            if (h == "480p") return "480p SD (Direct Stream)";
            if (h == "360p") return "360p SD (Direct Stream)";
            if (h == "240p") return "240p (Direct Stream)";
        }

        // 2. Fast FFprobe stream header probe (max 3.5s)
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var mediaUri) ||
                !StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false))
            {
                return "Original Quality (Direct Stream)";
            }

            string ffprobePath = SaveZonix.Core.MediaHelper.GetFfprobePath();
            var referers = StreamSecurityHelper.GetCandidateReferers(mediaUri);
            string refHeader = referers.FirstOrDefault(r => !string.IsNullOrEmpty(r)) ?? $"{mediaUri.Scheme}://{mediaUri.Authority}/";
            string originHeader = Uri.TryCreate(refHeader, UriKind.Absolute, out var rUri)
                ? $"{rUri.Scheme}://{rUri.Host}"
                : $"{mediaUri.Scheme}://{mediaUri.Authority}";

            var args = new[]
            {
                "-v", "error",
                "-user_agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36",
                "-headers", $"Referer: {refHeader}\r\nOrigin: {originHeader}\r\n",
                "-select_streams", "v:0",
                "-show_entries", "stream=width,height",
                "-of", "csv=p=0:s=x",
                mediaUri.AbsoluteUri
            };

            var (ok, _, stdout, _, _) = await SaveZonix.Core.MediaHelper.RunProcessAsync(
                ffprobePath, args, TimeSpan.FromMilliseconds(5000), ct);

            if (ok && !string.IsNullOrWhiteSpace(stdout))
            {
                var dimMatch = Regex.Match(stdout.Trim(), @"(\d{2,5})x(\d{2,5})");
                if (dimMatch.Success && int.TryParse(dimMatch.Groups[2].Value, out int height) && height > 0)
                {
                    if (height >= 4320) return "4320p 8K Ultra HD (Direct Stream)";
                    if (height >= 2160) return "2160p 4K Ultra HD (Direct Stream)";
                    if (height >= 1440) return "1440p 2K QHD (Direct Stream)";
                    if (height >= 1080) return "1080p Full HD (Direct Stream)";
                    if (height >= 720) return "720p HD (Direct Stream)";
                    if (height >= 480) return "480p SD (Direct Stream)";
                    return $"{height}p (Direct Stream)";
                }
            }
        }
        catch { }

        return "Original Quality (Direct Stream)";
    }

    internal void ExtractMetadataFromHtml(string html, StreamAnalysisResult result)
    {
        string? candidateTitle = null;
        // 0. Dedicated player API title (XNXX, XVideos: html5player.setVideoTitle('...'))
        var xnxxTitleMatch = Regex.Match(html, @"html5player\.setVideoTitle\s*\(\s*['""]([^'""]+)['""]\s*\)", RegexOptions.IgnoreCase);
        if (xnxxTitleMatch.Success && !string.IsNullOrWhiteSpace(xnxxTitleMatch.Groups[1].Value))
        {
            candidateTitle = xnxxTitleMatch.Groups[1].Value;
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var xnxxUrlMatch = Regex.Match(html, @"html5player\.setVideoURL\s*\(\s*['""]/[^/""]+/([^'""]+)['""]\s*\)", RegexOptions.IgnoreCase);
            if (xnxxUrlMatch.Success && !string.IsNullOrWhiteSpace(xnxxUrlMatch.Groups[1].Value))
            {
                candidateTitle = xnxxUrlMatch.Groups[1].Value.Trim('_').Replace('_', ' ');
            }
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var ogTitleMatch = Regex.Match(html, @"<meta\s+(?:property|name)=[""'](?:og:title|twitter:title)[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (ogTitleMatch.Success && !string.IsNullOrWhiteSpace(ogTitleMatch.Groups[1].Value))
            {
                candidateTitle = ogTitleMatch.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var inlineFreeMatch = Regex.Match(html, @"<span[^>]*class=[""'][^""']*inlineFree[^""']*[""'][^>]*>([^<]+)</span>", RegexOptions.IgnoreCase);
            if (inlineFreeMatch.Success && !string.IsNullOrWhiteSpace(inlineFreeMatch.Groups[1].Value))
            {
                candidateTitle = inlineFreeMatch.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var h1Match = Regex.Match(html, @"<h1[^>]*>(?:<span[^>]*>)?([^<]+)(?:</span>)?</h1>", RegexOptions.IgnoreCase);
            if (h1Match.Success && !string.IsNullOrWhiteSpace(h1Match.Groups[1].Value))
            {
                candidateTitle = h1Match.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var jsonTitleMatch = Regex.Match(html, @"[""']video_title[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (jsonTitleMatch.Success && !string.IsNullOrWhiteSpace(jsonTitleMatch.Groups[1].Value))
            {
                candidateTitle = jsonTitleMatch.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(candidateTitle))
        {
            var titleMatch = Regex.Match(html, @"<title>([^<]+)</title>", RegexOptions.IgnoreCase);
            if (titleMatch.Success)
            {
                candidateTitle = titleMatch.Groups[1].Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidateTitle))
        {
            result.Title = CleanTitle(candidateTitle);
        }

        // 2. Extract Description
        var ogDescMatch = Regex.Match(html, @"<meta\s+(?:property|name)=[""'](?:og:description|twitter:description|description)[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (ogDescMatch.Success)
        {
            result.Description = CleanDescription(WebUtility.HtmlDecode(ogDescMatch.Groups[1].Value).Trim());
        }

        // 3. Extract Thumbnail Image
        var xnxxThumbMatch = Regex.Match(html, @"html5player\.setThumbUrl(?:169)?\s*\(\s*['""]([^'""]+)['""]\s*\)", RegexOptions.IgnoreCase);
        if (xnxxThumbMatch.Success && !string.IsNullOrWhiteSpace(xnxxThumbMatch.Groups[1].Value))
        {
            result.ThumbnailUrl = xnxxThumbMatch.Groups[1].Value;
        }
        else
        {
            var ogImageMatch = Regex.Match(html, @"<meta\s+(?:property|name)=[""'](?:og:image|twitter:image|twitter:image:src)[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (ogImageMatch.Success)
            {
                result.ThumbnailUrl = ogImageMatch.Groups[1].Value;
            }
            else
            {
                var linkThumbMatch = Regex.Match(html, @"<link\s+rel=[""']image_src[""']\s+href=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (linkThumbMatch.Success)
                {
                    result.ThumbnailUrl = linkThumbMatch.Groups[1].Value;
                }
            }
        }

        // 4. Extract Duration
        var durMatch = Regex.Match(html, @"<meta\s+(?:property|itemprop)=[""'](?:video:duration|duration)[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (durMatch.Success)
        {
            result.DurationSeconds = ParseDurationSeconds(durMatch.Groups[1].Value);
        }
    }

    private static string CleanTitle(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "High-Definition Video";
        
        string decoded = WebUtility.HtmlDecode(rawTitle).Trim();
        decoded = Regex.Replace(decoded, @"^Watch\s+(?:Free\s+)?(?:Full\s+Video\s+)?", "", RegexOptions.IgnoreCase);
        // Correct regex without character range bug:
        decoded = Regex.Replace(decoded, @"\s*(?:[-–—|/•]|\s-\s)\s*(?:Pornhub(?:\.com|\.org)?|XNXX(?:\.COM)?|XVideos(?:\.com)?|xHamster(?:\.com)?|PixelFlix|YouTube|Instagram|PvrPlay|Twitter|TikTok|SpankBang|OKXXX)\s*$", "", RegexOptions.IgnoreCase);
        decoded = decoded.Trim(' ', '"', '\'', '“', '”', '‘', '’');
        return string.IsNullOrWhiteSpace(decoded) ? "High-Definition Video" : decoded.Trim();
    }

    private static string CleanDescription(string rawDesc)
    {
        if (string.IsNullOrWhiteSpace(rawDesc)) return string.Empty;
        string decoded = WebUtility.HtmlDecode(rawDesc).Trim();
        decoded = Regex.Replace(decoded, @"^Watch\s+(?:Free\s+)?(?:Full\s+Video\s+)?", "", RegexOptions.IgnoreCase);
        return decoded;
    }

    private static int ParseDurationSeconds(string input)
    {
        if (int.TryParse(input, out var sec)) return sec;
        var isoMatch = Regex.Match(input, @"PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?", RegexOptions.IgnoreCase);
        if (isoMatch.Success)
        {
            int h = int.TryParse(isoMatch.Groups[1].Value, out var v1) ? v1 : 0;
            int m = int.TryParse(isoMatch.Groups[2].Value, out var v2) ? v2 : 0;
            int s = int.TryParse(isoMatch.Groups[3].Value, out var v3) ? v3 : 0;
            return (h * 3600) + (m * 60) + s;
        }
        return 0;
    }

    private static string DetectPlatformName(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("pornhub") || host.Contains("phncdn")) return "Pornhub";
        if (host.Contains("xnxx")) return "XNXX";
        if (host.Contains("xvideos")) return "XVideos";
        if (host.Contains("xhaccess") || host.Contains("xhamster")) return "xHamster";
        if (host.Contains("pixelflix")) return "PixelFlix";
        if (host.Contains("youtube") || host.Contains("googlevideo")) return "YouTube";
        if (host.Contains("instagram")) return "Instagram";
        if (host.Contains("twitch")) return "Twitch";
        if (host.Contains("vimeo")) return "Vimeo";
        return uri.Host.Replace("www.", "");
    }

    private static string GetSmartFallbackTitle(Uri uri)
    {
        string platform = DetectPlatformName(uri);
        return $"{platform} Video Stream";
    }

    internal Task<(string Content, Uri FinalUri, string ContentType)> FetchContentWithNegotiationAsync(string url, CancellationToken ct = default) =>
        FetchContentWithNegotiationInternalAsync(url, ct);

    private async Task<(string Content, Uri FinalUri, string ContentType)> FetchContentWithNegotiationInternalAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var targetUri) ||
            !StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false))
        {
            throw new InvalidOperationException("Invalid or blocked target URL.");
        }

        bool isTubeHost =
            targetUri.Host.Contains("freepornvideo.sex", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("mat6tube.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("pron.click", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("pornhub.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("pornhub.org", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("phncdn.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("xnxx.com", StringComparison.OrdinalIgnoreCase) ||
            targetUri.Host.Contains("xvideos.com", StringComparison.OrdinalIgnoreCase);

        if (isTubeHost && !IsDirectMediaExtension(targetUri))
        {
            var (curlHtml, effUri, effCt) = await FetchWithCurlDetailedAsync(url, targetUri, isTubeHost, ct);
            if (!string.IsNullOrWhiteSpace(curlHtml))
            {
                return (curlHtml, effUri ?? targetUri, effCt ?? "text/html");
            }
        }

        string? vaultCookie = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(targetUri);
        string? effectiveCookie = !string.IsNullOrEmpty(vaultCookie)
            ? vaultCookie
            : (isTubeHost ? "platform=pc; bs=1; ss=1; accessAgeDisclaimerPH=1; age_verified=1; _sv=1" : null);

        var referers = StreamSecurityHelper.GetCandidateReferers(targetUri);
        foreach (var referer in referers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
                if (!string.IsNullOrEmpty(effectiveCookie))
                    request.Headers.TryAddWithoutValidation("Cookie", effectiveCookie);
                if (!string.IsNullOrEmpty(referer))
                    request.Headers.TryAddWithoutValidation("Referer", referer);

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                {
                    var finalUri = response.RequestMessage?.RequestUri ?? targetUri;
                    var cType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                    var len = response.Content.Headers.ContentLength ?? 0;

                    if (cType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                        (cType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) && len > 1024 * 1024) ||
                        len > 10 * 1024 * 1024)
                    {
                        return ("__DIRECT_VIDEO__", finalUri, string.IsNullOrEmpty(cType) ? "video/mp4" : cType);
                    }

                    var body = await ReadBoundedTextAsync(response.Content, 8 * 1024 * 1024, ct);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        return (body, finalUri, cType);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        try
        {
            using var finalReq = new HttpRequestMessage(HttpMethod.Get, targetUri);
            finalReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            finalReq.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            if (!string.IsNullOrEmpty(effectiveCookie))
                finalReq.Headers.TryAddWithoutValidation("Cookie", effectiveCookie);

            using var finalRes = await _httpClient.SendAsync(finalReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (finalRes.StatusCode == HttpStatusCode.Forbidden)
            {
                var (curlHtml, effUri, effCt) = await FetchWithCurlDetailedAsync(url, targetUri, isTubeHost, ct);
                if (!string.IsNullOrWhiteSpace(curlHtml))
                {
                    return (curlHtml, effUri ?? targetUri, effCt ?? "text/html");
                }
                throw new HttpRequestException($"Site '{targetUri.Host}' rejected automated requests (HTTP 403). Please play the video in Chrome and use the SaveZonix extension.");
            }

            finalRes.EnsureSuccessStatusCode();
            var finalUri = finalRes.RequestMessage?.RequestUri ?? targetUri;
            var resCt = finalRes.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var resLen = finalRes.Content.Headers.ContentLength ?? 0;

            if (resCt.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || resLen > 10 * 1024 * 1024)
            {
                return ("__DIRECT_VIDEO__", finalUri, string.IsNullOrEmpty(resCt) ? "video/mp4" : resCt);
            }

            var content = await ReadBoundedTextAsync(finalRes.Content, 8 * 1024 * 1024, ct);
            return (content, finalUri, resCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is HttpRequestException hre && hre.Message.Contains("rejected automated requests", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }

            var (curlHtml, effUri, effCt) = await FetchWithCurlDetailedAsync(url, targetUri, isTubeHost, ct);
            if (!string.IsNullOrWhiteSpace(curlHtml))
            {
                return (curlHtml, effUri ?? targetUri, effCt ?? "text/html");
            }
            throw;
        }
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        int total = 0;
        int read;
        while (total < maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - total)), ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static async Task<string?> FetchHtmlWithCurlAsync(string url, Uri targetUri)
    {
        var (html, _, _) = await FetchWithCurlDetailedAsync(url, targetUri, sendTubeAgeCookies: false, CancellationToken.None);
        return html;
    }

    private static async Task<(string? Html, Uri? EffectiveUri, string? ContentType)> FetchWithCurlDetailedAsync(
        string url, Uri targetUri, bool sendTubeAgeCookies, CancellationToken ct)
    {
        if (!StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false))
            return (null, null, null);

        string? tempFile = null;
        Process? process = null;
        try
        {
            string executable = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "curl.exe")
                : "curl";
            tempFile = Path.Combine(Path.GetTempPath(), $"zonix_curl_{Guid.NewGuid():N}.html");
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--silent");
            startInfo.ArgumentList.Add("--show-error");
            startInfo.ArgumentList.Add("--fail");
            startInfo.ArgumentList.Add("--location");
            startInfo.ArgumentList.Add("--max-time");
            startInfo.ArgumentList.Add("30");
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(tempFile);
            startInfo.ArgumentList.Add("--write-out");
            startInfo.ArgumentList.Add("%{url_effective}\t%{content_type}");
            startInfo.ArgumentList.Add("--user-agent");
            startInfo.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36");
            startInfo.ArgumentList.Add("--header");
            startInfo.ArgumentList.Add("Accept-Language: en-US,en;q=0.9");

            string? cookieHeader = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(targetUri);
            if (string.IsNullOrEmpty(cookieHeader) && sendTubeAgeCookies)
            {
                cookieHeader = "platform=pc; bs=1; ss=1; accessAgeDisclaimerPH=1; age_verified=1; _sv=1";
            }
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                startInfo.ArgumentList.Add("--header");
                startInfo.ArgumentList.Add($"Cookie: {cookieHeader}");
            }

            var candidateReferers = StreamSecurityHelper.GetCandidateReferers(targetUri);
            string referer = candidateReferers.Count > 0 ? candidateReferers[0] : $"{targetUri.Scheme}://{targetUri.Host}/";
            startInfo.ArgumentList.Add("--referer");
            startInfo.ArgumentList.Add(referer);

            if (Uri.TryCreate(referer, UriKind.Absolute, out var rUri))
            {
                startInfo.ArgumentList.Add("--header");
                startInfo.ArgumentList.Add($"Origin: {rUri.Scheme}://{rUri.Host}");
            }

            startInfo.ArgumentList.Add(url);

            process = Process.Start(startInfo);
            if (process == null) return (null, null, null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                MediaHelper.SafeKillProcessTree(process);
                if (ct.IsCancellationRequested) throw;
                return (null, null, null);
            }

            string metaLine = (await stdoutTask).Trim();
            _ = await stderrTask;

            if (process.ExitCode != 0 || !File.Exists(tempFile))
            {
                return (null, null, null);
            }

            Uri? effUri = null;
            string? effCt = null;
            var metaParts = metaLine.Split('\t');
            if (metaParts.Length >= 1 && Uri.TryCreate(metaParts[0].Trim(), UriKind.Absolute, out var u))
                effUri = u;
            if (metaParts.Length >= 2 && !string.IsNullOrWhiteSpace(metaParts[1]))
                effCt = metaParts[1].Split(';')[0].Trim();

            string html = await File.ReadAllTextAsync(tempFile, ct);
            Console.WriteLine($"[Curl Fetcher] curl exit={process.ExitCode}, html={html.Length} bytes for {targetUri.Host}");

            return (html.Contains("#EXTM3U") || html.Length > 200) ? (html, effUri, effCt) : (null, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.WriteLine($"[Curl Fetcher] fallback failed: {ex.Message}");
            return (null, null, null);
        }
        finally
        {
            process?.Dispose();
            try { if (!string.IsNullOrEmpty(tempFile) && File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static string SafeUnescapeStreamUrl(string raw, bool alreadyJsonDecoded = false)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        string s = raw;
        if (!alreadyJsonDecoded)
        {
            s = s.Replace("\\/", "/")
                 .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
                 .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
                 .Replace("\\u003D", "=", StringComparison.OrdinalIgnoreCase)
                 .Replace("\\u003F", "?", StringComparison.OrdinalIgnoreCase);
        }
        return s.Replace("&amp;", "&").Trim();
    }

    internal static string? ExtractBalancedJsonBlock(string source, string propertyName, char openChar, char closeChar)
    {
        if (string.IsNullOrEmpty(source)) return null;
        var keyMatch = Regex.Match(source, $@"[""']{Regex.Escape(propertyName)}[""']\s*:\s*{Regex.Escape(openChar.ToString())}", RegexOptions.IgnoreCase);
        if (!keyMatch.Success) return null;

        int startIdx = source.IndexOf(openChar, keyMatch.Index + propertyName.Length);
        if (startIdx < 0) return null;

        int depth = 0;
        bool inString = false;
        char quoteChar = '\0';
        for (int i = startIdx; i < source.Length; i++)
        {
            char c = source[i];
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == quoteChar) inString = false;
                continue;
            }
            if (c == '"' || c == '\'') { inString = true; quoteChar = c; continue; }
            if (c == openChar) depth++;
            else if (c == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    return source.Substring(startIdx, i - startIdx + 1);
                }
            }
        }
        return null;
    }

    private async Task<(string? MasterUrl, List<StreamQuality> Qualities)> ExtractStreamsFromHtmlAsync(
        string html, Uri baseUri, int depth, HashSet<string> visited, CancellationToken ct)
    {
        string cleanedHtml = html.Replace("\\/", "/");
        var qualities = new List<StreamQuality>();

        // 0. Dedicated XNXX & XVideos Player Stream Extractor
        var xnxxHlsMatch = Regex.Match(cleanedHtml, @"html5player\.setVideoHLS\s*\(\s*['""]([^'""]+\.m3u8[^'""]*)['""]\s*\)", RegexOptions.IgnoreCase);
        if (xnxxHlsMatch.Success)
        {
            string hlsUrl = SafeUnescapeStreamUrl(xnxxHlsMatch.Groups[1].Value);
            return (ResolveUrl(baseUri, hlsUrl), qualities);
        }

        var xnxxHighMatch = Regex.Match(cleanedHtml, @"html5player\.setVideoUrlHigh\s*\(\s*['""]([^'""]+\.mp4[^'""]*)['""]\s*\)", RegexOptions.IgnoreCase);
        if (xnxxHighMatch.Success)
        {
            string highUrl = SafeUnescapeStreamUrl(xnxxHighMatch.Groups[1].Value);
            qualities.Add(new StreamQuality
            {
                Resolution = "1080p Full HD (High Quality)",
                Url = ResolveUrl(baseUri, highUrl),
                IsDirectFile = true,
                Bandwidth = 5000000
            });
            var xnxxLowMatch = Regex.Match(cleanedHtml, @"html5player\.setVideoUrlLow\s*\(\s*['""]([^'""]+\.mp4[^'""]*)['""]\s*\)", RegexOptions.IgnoreCase);
            if (xnxxLowMatch.Success)
            {
                string lowUrl = SafeUnescapeStreamUrl(xnxxLowMatch.Groups[1].Value);
                qualities.Add(new StreamQuality
                {
                    Resolution = "360p SD (Low Quality)",
                    Url = ResolveUrl(baseUri, lowUrl),
                    IsDirectFile = true,
                    Bandwidth = 800000
                });
            }
            var sortedXnxx = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sortedXnxx[0].Url, sortedXnxx);
        }

        // 0a. xHamster Multi-Resolution HLS & HTML5 Stream Parser
        try
        {
            var xhMultiMatch = Regex.Match(cleanedHtml, @"(https?:\/\/[^\s""'<>]+multi=[^\s""'<>]+\/[^\s""'<>]+\/(?:_TPL_|\d+p)[^\s""'<>]+\.m3u8)", RegexOptions.IgnoreCase);
            if (!xhMultiMatch.Success)
            {
                xhMultiMatch = Regex.Match(cleanedHtml, @"(https?:\/\/[^\s""'<>]+multi=[^\s""'<>]+\.m3u8)", RegexOptions.IgnoreCase);
            }

            if (xhMultiMatch.Success)
            {
                string masterRawUrl = xhMultiMatch.Groups[1].Value;
                var multiPartMatch = Regex.Match(masterRawUrl, @"multi=([^/&]+)");
                if (multiPartMatch.Success)
                {
                    string multiPart = multiPartMatch.Groups[1].Value;
                    var labelMatches = Regex.Matches(multiPart, @"(\d+p)");
                    var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (Match lm in labelMatches)
                    {
                        string label = lm.Groups[1].Value.ToLowerInvariant();
                        if (!seenLabels.Add(label)) continue;

                        string specificPlaylistUrl = Regex.IsMatch(masterRawUrl, @"\/(_TPL_|\d+p)")
                            ? Regex.Replace(masterRawUrl, @"\/(_TPL_|\d+p)", $"/{label}")
                            : masterRawUrl;

                        int h = int.TryParse(Regex.Match(label, @"\d+").Value, out var ph) ? ph : 720;
                        string resDisplay = h >= 2160 ? $"{label} 4K Ultra HD" : (h >= 1080 ? $"{label} Full HD" : (h >= 720 ? $"{label} HD" : $"{label} SD"));
                        qualities.Add(new StreamQuality
                        {
                            Resolution = resDisplay,
                            Url = specificPlaylistUrl,
                            Bandwidth = h * 7000L,
                            IsDirectFile = false
                        });
                    }
                }
            }

            var jsonSourcesMatches = Regex.Matches(cleanedHtml, @"""(?:sources|hls|mp4)""\s*:\s*\{([^}]+)\}", RegexOptions.IgnoreCase);
            foreach (Match jsm in jsonSourcesMatches)
            {
                var kvPairs = Regex.Matches(jsm.Groups[1].Value, @"""(\d+p)""\s*:\s*""(https?:[^""]+)""", RegexOptions.IgnoreCase);
                foreach (Match kv in kvPairs)
                {
                    string label = kv.Groups[1].Value;
                    string streamUrl = SafeUnescapeStreamUrl(kv.Groups[2].Value);
                    int h = int.TryParse(Regex.Match(label, @"\d+").Value, out var ph) ? ph : 720;
                    if (!qualities.Any(q => q.Url == streamUrl))
                    {
                        qualities.Add(new StreamQuality
                        {
                            Resolution = h >= 2160 ? $"{label} 4K Ultra HD" : (h >= 1080 ? $"{label} Full HD" : (h >= 720 ? $"{label} HD" : $"{label} SD")),
                            Url = streamUrl,
                            Bandwidth = h * 7000L,
                            IsDirectFile = !streamUrl.Contains(".m3u8")
                        });
                    }
                }
            }

            if (qualities.Count == 0 && (baseUri.Host.Contains("xhamster") || cleanedHtml.Contains("xhcdn") || cleanedHtml.Contains("xhpingcdn")))
            {
                var xhUrls = Regex.Matches(cleanedHtml, @"(https?:\/\/[^\s""'<>]*(?:xhcdn|xhpingcdn)[^\s""'<>]+\.m3u8[^\s""'<>]*)", RegexOptions.IgnoreCase);
                foreach (Match xu in xhUrls)
                {
                    string mUrl = SafeUnescapeStreamUrl(xu.Groups[1].Value);
                    if (!qualities.Any(q => q.Url == mUrl))
                    {
                        qualities.Add(new StreamQuality
                        {
                            Resolution = "1080p Full HD (xHamster Stream)",
                            Url = mUrl,
                            Bandwidth = 5000000L,
                            IsDirectFile = false
                        });
                    }
                }
            }

            if (qualities.Count > 0)
            {
                var sortedQualities = qualities.OrderByDescending(q => q.Bandwidth).ToList();
                return (sortedQualities[0].Url, sortedQualities);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[xHamster Extractor Error] {ex.Message}");
        }

        // 0b. mat6tube & pvvstream direct MP4 Full Video Extractor
        var mat6Matches = Regex.Matches(cleanedHtml, @"(https?:\/\/[^""'\s<>]*(?:pvvstream\.pro\/videos\/)[^""'\s<>]*(?:vid_)(?:\d+p)\.mp4[^""'\s<>]*)", RegexOptions.IgnoreCase);
        foreach (Match m6 in mat6Matches)
        {
            string streamUrl = SafeUnescapeStreamUrl(m6.Groups[1].Value);
            string label = streamUrl.Contains("1080p") ? "1080p Full HD" :
                           streamUrl.Contains("720p") ? "720p HD" :
                           streamUrl.Contains("480p") ? "480p SD" :
                           streamUrl.Contains("360p") ? "360p SD" :
                           streamUrl.Contains("240p") ? "240p SD" : "720p HD";

            if (!qualities.Any(q => q.Url == streamUrl))
            {
                int h = int.TryParse(Regex.Match(label, @"\d+").Value, out var ph) ? ph : 720;
                qualities.Add(new StreamQuality
                {
                    Resolution = label,
                    Url = streamUrl,
                    IsDirectFile = true,
                    Bandwidth = h * 5000
                });
            }
        }
        if (qualities.Count > 0)
        {
            var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sorted[0].Url, sorted);
        }

        // 0c. Parse SpankBang & Tube stream_data
        var streamDataMatches = Regex.Matches(cleanedHtml, @"(?:var\s+)?(?:stream_data|play_streams|video_sources|sources_data|streams)\s*=\s*(\{[\s\S]*?\});", RegexOptions.IgnoreCase);
        foreach (Match sdm in streamDataMatches)
        {
            try
            {
                string jsonText = sdm.Groups[1].Value.Trim();
                using var sDoc = JsonDocument.Parse(jsonText);
                foreach (var prop in sDoc.RootElement.EnumerateObject())
                {
                    string qLabel = prop.Name;
                    string? sUrl = null;
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in prop.Value.EnumerateArray())
                        {
                            var strVal = item.GetString();
                            if (!string.IsNullOrEmpty(strVal) && (strVal.Contains(".mp4") || strVal.Contains(".m3u8") || strVal.Contains(".webm") || strVal.StartsWith("http", StringComparison.OrdinalIgnoreCase)))
                            {
                                sUrl = strVal;
                                break;
                            }
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        sUrl = prop.Value.GetString();
                    }

                    if (!string.IsNullOrEmpty(sUrl) && (sUrl.Contains(".mp4") || sUrl.Contains(".m3u8") || sUrl.Contains(".webm") || sUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)))
                    {
                        string cleanUrl = SafeUnescapeStreamUrl(sUrl, alreadyJsonDecoded: true);
                        int h = int.TryParse(Regex.Match(qLabel, @"\d+").Value, out var ph) ? ph : 720;
                        if (!qualities.Any(q => q.Url == cleanUrl))
                        {
                            qualities.Add(new StreamQuality
                            {
                                Resolution = $"{qLabel.ToUpperInvariant()} (Direct)",
                                Url = cleanUrl,
                                IsDirectFile = !cleanUrl.Contains(".m3u8"),
                                Bandwidth = h * 5000
                            });
                        }
                    }
                }
                if (qualities.Count > 0)
                {
                    var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
                    return (sorted[0].Url, sorted);
                }
            }
            catch { }
        }

        // 0b. Parse Direct stream_url assignments
        var directStreamUrlMatches = Regex.Matches(cleanedHtml, @"(?:var\s+)?(?:stream_url|main_stream|video_stream|streamUrl|mediaUrl)\s*=\s*[""'](https?:[^""']+\.(?:mp4|m3u8|webm)[^""']*)[""']", RegexOptions.IgnoreCase);
        foreach (Match dsu in directStreamUrlMatches)
        {
            string cleanUrl = SafeUnescapeStreamUrl(dsu.Groups[1].Value);
            if (!qualities.Any(q => q.Url == cleanUrl))
            {
                qualities.Add(new StreamQuality
                {
                    Resolution = "1080p Full HD (Direct)",
                    Url = cleanUrl,
                    IsDirectFile = !cleanUrl.Contains(".m3u8"),
                    Bandwidth = 4500000
                });
            }
        }
        if (qualities.Count > 0)
        {
            var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sorted[0].Url, sorted);
        }

        // 0c. Parse JWPlayer / Custom Player Playlist
        var playlistMatches = Regex.Matches(cleanedHtml, @"(?:window\.)?(?:playlist|playerConfig|videoData|playerSetup)\s*=\s*(\{[\s\S]*?\});", RegexOptions.IgnoreCase);
        foreach (Match pm in playlistMatches)
        {
            try
            {
                string jsonText = pm.Groups[1].Value.Trim();
                using var pDoc = JsonDocument.Parse(jsonText);
                if (pDoc.RootElement.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sItem in sourcesEl.EnumerateArray())
                    {
                        if (sItem.TryGetProperty("file", out var fileEl))
                        {
                            string fileUrl = fileEl.GetString() ?? "";
                            string label = sItem.TryGetProperty("label", out var lblEl) ? lblEl.GetString() ?? "720" : "720";
                            if (!string.IsNullOrEmpty(fileUrl) && (fileUrl.Contains(".mp4") || fileUrl.Contains(".m3u8") || fileUrl.Contains(".webm")))
                            {
                                string cleanFileUrl = SafeUnescapeStreamUrl(fileUrl, alreadyJsonDecoded: true);
                                int h = int.TryParse(Regex.Match(label, @"\d+").Value, out var ph) ? ph : 720;
                                qualities.Add(new StreamQuality
                                {
                                    Resolution = $"{h}p HD",
                                    Url = cleanFileUrl,
                                    IsDirectFile = !cleanFileUrl.Contains(".m3u8"),
                                    Bandwidth = h * 5000
                                });
                            }
                        }
                    }
                    if (qualities.Count > 0)
                    {
                        var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
                        return (sorted[0].Url, sorted);
                    }
                }
            }
            catch { }
        }

        // 0b. Parse Generic Source Objects
        var genericSources = Regex.Matches(cleanedHtml, @"\{[^{}]*[""']file[""']\s*:\s*[""'](https?:[^""']+\.(?:mp4|m3u8|webm)[^""']*)[""'][^{}]*\}", RegexOptions.IgnoreCase);
        foreach (Match gMatch in genericSources)
        {
            string block = gMatch.Value;
            var fileMatch = Regex.Match(block, @"[""']file[""']\s*:\s*[""']([^""']+)[""']");
            var labelMatch = Regex.Match(block, @"[""']label[""']\s*:\s*[""']?(\d+p?|\w+)[""']?");
            if (fileMatch.Success)
            {
                string rawUrl = SafeUnescapeStreamUrl(fileMatch.Groups[1].Value);
                if (rawUrl.Contains("/tr_") || rawUrl.Contains("_tr.")) continue;
                string lbl = labelMatch.Success ? labelMatch.Groups[1].Value : "720";
                int h = int.TryParse(Regex.Match(lbl, @"\d+").Value, out var ph) ? ph : 720;
                if (!qualities.Any(q => q.Url == rawUrl))
                {
                    qualities.Add(new StreamQuality
                    {
                        Resolution = $"{h}p HD",
                        Url = rawUrl,
                        IsDirectFile = !rawUrl.Contains(".m3u8"),
                        Bandwidth = h * 5000
                    });
                }
            }
        }
        if (qualities.Count > 0)
        {
            var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sorted[0].Url, sorted);
        }

        // 0d. Balanced-bracket extraction for mediaDefinitions JSON array
        string? mediaDefsJson = ExtractBalancedJsonBlock(cleanedHtml, "mediaDefinitions", '[', ']');
        if (!string.IsNullOrEmpty(mediaDefsJson))
        {
            try
            {
                using var mdDoc = JsonDocument.Parse(mediaDefsJson);
                foreach (var item in mdDoc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("videoUrl", out var vUrlEl) && item.TryGetProperty("format", out var fmtEl))
                    {
                        string? vUrl = vUrlEl.GetString();
                        string? fmt = fmtEl.GetString();
                        if (!string.IsNullOrEmpty(vUrl) && (fmt == "hls" || vUrl.Contains(".m3u8")))
                        {
                            int height = 720;
                            if (item.TryGetProperty("height", out var hEl))
                            {
                                if (hEl.ValueKind == JsonValueKind.Number) hEl.TryGetInt32(out height);
                                else if (hEl.ValueKind == JsonValueKind.String) int.TryParse(hEl.GetString(), out height);
                            }
                            string qLabel = item.TryGetProperty("quality", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString() ?? $"{height}p" : $"{height}p";
                            if (!qLabel.EndsWith("p", StringComparison.OrdinalIgnoreCase)) qLabel += "p";

                            if (!qualities.Any(q => q.Url == vUrl))
                            {
                                qualities.Add(new StreamQuality
                                {
                                    Resolution = $"{qLabel} HD ({height}p)",
                                    Url = vUrl,
                                    Bandwidth = height * 4500,
                                    IsDirectFile = false
                                });
                            }
                        }
                    }
                }
                if (qualities.Count > 0)
                {
                    var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
                    return (sorted[0].Url, sorted);
                }
            }
            catch { }
        }

        // 1. Check for Master Playlist in JSON (e.g. master.m3u8)
        var masterMatch = Regex.Match(cleanedHtml, @"[""']videoUrl[""']\s*:\s*[""']([^""']*master\.m3u8[^""']*)[""']", RegexOptions.IgnoreCase);
        if (masterMatch.Success)
        {
            return (masterMatch.Groups[1].Value, qualities);
        }

        // 2. OpenGraph / Twitter Player video streams
        var ogVideoMatch = Regex.Match(cleanedHtml, @"<meta\s+(?:property|name)=[""'](?:og:video|og:video:url|og:video:secure_url|twitter:player:stream)[""']\s+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (ogVideoMatch.Success)
        {
            string ogUrl = ogVideoMatch.Groups[1].Value;
            if (ogUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || ogUrl.Contains("/hls/"))
            {
                return (ResolveUrl(baseUri, ogUrl), qualities);
            }
            else if (ogUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || ogUrl.Contains(".mp4?"))
            {
                qualities.Add(new StreamQuality { Resolution = "1080p Full HD (Direct)", Url = ResolveUrl(baseUri, ogUrl), IsDirectFile = true });
                return (ResolveUrl(baseUri, ogUrl), qualities);
            }
        }

        // 3. HTML5 <video> and <source> tags
        var videoTagMatch = Regex.Match(cleanedHtml, @"<(?:video|source)[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (videoTagMatch.Success)
        {
            string srcUrl = videoTagMatch.Groups[1].Value;
            if (!srcUrl.StartsWith("blob:") && !srcUrl.StartsWith("data:"))
            {
                string resolved = ResolveUrl(baseUri, srcUrl);
                if (resolved.Contains(".m3u8") || resolved.Contains("/hls/"))
                {
                    return (resolved, qualities);
                }
                else if (resolved.Contains(".mp4") || resolved.Contains(".webm"))
                {
                    qualities.Add(new StreamQuality { Resolution = "1080p Full HD (HTML5 Video)", Url = resolved, IsDirectFile = true });
                    return (resolved, qualities);
                }
            }
        }

        // 4. KVS/tube player configuration. Prefer this signed URL over the
        // public JSON-LD contentUrl, which is only an unsigned descriptor and
        // cannot be downloaded directly.
        var kvsVideoUrls = Regex.Matches(
            cleanedHtml,
            "\\bvideo_(?:alt_)?url\\s*[:=]\\s*['\\\"]([^'\\\"]+)['\\\"]",
            RegexOptions.IgnoreCase);
        foreach (Match match in kvsVideoUrls)
        {
            string streamUrl = WebUtility.HtmlDecode(match.Groups[1].Value).Replace("\\/", "/");
            if (!streamUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            bool isLowQuality = match.Value.Contains("video_alt_url", StringComparison.OrdinalIgnoreCase) ||
                                streamUrl.Contains("_lq.", StringComparison.OrdinalIgnoreCase);
            if (!qualities.Any(q => q.Url == streamUrl))
            {
                qualities.Add(new StreamQuality
                {
                    Resolution = isLowQuality ? "480p SD (KVS Direct)" : "Original Quality (KVS Direct)",
                    Url = streamUrl,
                    IsDirectFile = true,
                    Bandwidth = isLowQuality ? 1100000 : 4500000
                });
            }
        }
        if (qualities.Count > 0)
        {
            var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sorted[0].Url, sorted);
        }

        // 5. JSON-LD VideoObject schema
        var jsonLdMatches = Regex.Matches(cleanedHtml, @"<script[^>]+type=[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match jsonLd in jsonLdMatches)
        {
            try
            {
                string jsonText = jsonLd.Groups[1].Value.Trim();
                var contentUrlMatch = Regex.Match(jsonText, @"[""']contentUrl[""']\s*:\s*[""']([^""']+)[""']");
                if (contentUrlMatch.Success)
                {
                    string cUrl = ResolveUrl(baseUri, contentUrlMatch.Groups[1].Value);
                    if (cUrl.Contains(".m3u8") || cUrl.Contains(".mp4"))
                    {
                        return (cUrl, qualities);
                    }
                }
            }
            catch { }
        }

        // 6. Parse quality entries from JSON mediaDefinitions / flashvars
        var qualityBlocks = Regex.Matches(cleanedHtml, @"\{[^{}]*[""']videoUrl[""']\s*:\s*[""']([^""']+)[""'][^{}]*\}", RegexOptions.IgnoreCase);
        foreach (Match block in qualityBlocks)
        {
            string blockText = block.Value;
            var urlMatch = Regex.Match(blockText, @"[""']videoUrl[""']\s*:\s*[""']([^""']+)[""']");
            var qMatch = Regex.Match(blockText, @"[""']quality[""']\s*:\s*(?:[""']([^""']+)[""']|\[([^\]]+)\]|(\d+))");

            if (urlMatch.Success)
            {
                string streamUrl = urlMatch.Groups[1].Value;
                if (streamUrl.Contains("master.m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    return (streamUrl, qualities);
                }

                string qVal = "1080";
                if (qMatch.Success)
                {
                    qVal = !string.IsNullOrEmpty(qMatch.Groups[1].Value) ? qMatch.Groups[1].Value :
                           !string.IsNullOrEmpty(qMatch.Groups[3].Value) ? qMatch.Groups[3].Value : "1080";
                }

                int h = int.TryParse(qVal, out var parsedH) ? parsedH : 1080;
                string res = h switch
                {
                    2160 => "3840x2160",
                    1440 => "2560x1440",
                    1080 => "1920x1080",
                    720 => "1280x720",
                    480 => "854x480",
                    360 => "640x360",
                    240 => "426x240",
                    _ => $"{h}p"
                };

                long estBw = h switch
                {
                    2160 => 12000000,
                    1440 => 8000000,
                    1080 => 4100000,
                    720 => 2200000,
                    480 => 1100000,
                    360 => 700000,
                    _ => 400000
                };

                if (!qualities.Any(q => q.Url == streamUrl))
                {
                    qualities.Add(new StreamQuality
                    {
                        Resolution = res,
                        Bandwidth = estBw,
                        Url = streamUrl
                    });
                }
            }
        }

        if (qualities.Count > 0)
        {
            var master = qualities.FirstOrDefault(q => q.Url.Contains("master.m3u8", StringComparison.OrdinalIgnoreCase));
            if (master != null)
            {
                return (master.Url, qualities);
            }

            qualities = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (qualities[0].Url, qualities);
        }

        // 7. Direct general M3U8 match
        var generalMatch = Regex.Match(cleanedHtml, @"(https?://[^\s""'<>]+\.m3u8[^\s""'<>]*)", RegexOptions.IgnoreCase);
        if (generalMatch.Success)
        {
            return (generalMatch.Groups[1].Value, qualities);
        }

        // 8. Relative M3U8 match
        var relativeMatch = Regex.Match(cleanedHtml, @"[""'](/[^""'\s<>]+\.m3u8[^""'\s<>]*)[""']", RegexOptions.IgnoreCase);
        if (relativeMatch.Success)
        {
            return (ResolveUrl(baseUri, relativeMatch.Groups[1].Value), qualities);
        }

        // 9. Embedded player iframe checking (bounded depth & cycle guard)
        if (depth < 3)
        {
            foreach (Match iframeMatch in Regex.Matches(cleanedHtml, @"<iframe[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            {
                string iframeSrc = ResolveUrl(baseUri, iframeMatch.Groups[1].Value);
                if (!iframeSrc.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
                    iframeSrc.Contains("doubleclick", StringComparison.OrdinalIgnoreCase) ||
                    iframeSrc.Contains("googlesyndication", StringComparison.OrdinalIgnoreCase) ||
                    iframeSrc.Contains("facebook.com", StringComparison.OrdinalIgnoreCase) ||
                    !visited.Add($"iframe:{iframeSrc}"))
                {
                    continue;
                }

                try
                {
                    var (iframeContent, iframeUri, _) = await FetchContentWithNegotiationInternalAsync(iframeSrc, ct);
                    var (innerMaster, innerQ) = await ExtractStreamsFromHtmlAsync(iframeContent, iframeUri, depth + 1, visited, ct);
                    if (!string.IsNullOrEmpty(innerMaster) || innerQ.Count > 0)
                    {
                        return (innerMaster, innerQ);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
        }

        // 10. Multi-Quality MP4 Stream Matcher
        var allMp4Matches = Regex.Matches(cleanedHtml, @"(https?://[^\s""'<>]+\.(?:mp4|webm)[^\s""'<>]*)", RegexOptions.IgnoreCase);
        foreach (Match m in allMp4Matches)
        {
            string vUrl = SafeUnescapeStreamUrl(m.Groups[1].Value);
            if (vUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;
            if (vUrl.Contains("preview") && !vUrl.Contains("video") && allMp4Matches.Count > 1) continue;

            int height = 720;
            if (vUrl.Contains("2160") || vUrl.Contains("4k")) height = 2160;
            else if (vUrl.Contains("1440") || vUrl.Contains("2k")) height = 1440;
            else if (vUrl.Contains("1080")) height = 1080;
            else if (vUrl.Contains("720")) height = 720;
            else if (vUrl.Contains("480")) height = 480;
            else if (vUrl.Contains("360")) height = 360;

            string resName = height switch
            {
                2160 => "4K Ultra HD (3840x2160)",
                1440 => "2K QHD (2560x1440)",
                1080 => "1080p Full HD (1920x1080)",
                720 => "720p HD (1280x720)",
                480 => "480p SD (854x480)",
                360 => "360p (640x360)",
                _ => $"{height}p HD"
            };

            long bw = height switch
            {
                2160 => 14000000,
                1440 => 8500000,
                1080 => 4500000,
                720 => 2400000,
                480 => 1200000,
                _ => 800000
            };

            if (!qualities.Any(q => q.Url == vUrl))
            {
                qualities.Add(new StreamQuality
                {
                    Resolution = resName,
                    Url = vUrl,
                    IsDirectFile = true,
                    Bandwidth = bw
                });
            }

            // Only probe sibling 720p/1080p variants on verified xhcdn/xhpingcdn hosts via HEAD confirmation
            if (height == 480 && (vUrl.Contains("xhpingcdn", StringComparison.OrdinalIgnoreCase) || vUrl.Contains("xhcdn", StringComparison.OrdinalIgnoreCase)))
            {
                string url720 = vUrl.Replace("480p", "720p");
                if (!qualities.Any(q => q.Url == url720) && await ConfirmUrlExistsAsync(url720, ct))
                {
                    qualities.Add(new StreamQuality { Resolution = "720p HD (1280x720)", Url = url720, IsDirectFile = true, Bandwidth = 2400000 });
                }
                string url1080 = vUrl.Replace("480p", "1080p");
                if (!qualities.Any(q => q.Url == url1080) && await ConfirmUrlExistsAsync(url1080, ct))
                {
                    qualities.Add(new StreamQuality { Resolution = "1080p Full HD (1920x1080)", Url = url1080, IsDirectFile = true, Bandwidth = 4500000 });
                }
            }
        }

        if (qualities.Count > 0)
        {
            var sorted = qualities.OrderByDescending(q => q.Bandwidth).ToList();
            return (sorted[0].Url, sorted);
        }

        return (null, qualities);
    }

    internal static List<StreamQuality> ParseMasterPlaylistStatic(string content, Uri baseUri) => ParseMasterPlaylist(content, baseUri);

    internal static List<StreamQuality> ParseMasterPlaylist(string content, Uri baseUri)
    {
        var qualities = new List<StreamQuality>();
        var audioGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        // First collect #EXT-X-MEDIA TYPE=AUDIO entries by GROUP-ID
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) ||
                !line.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var grpMatch = Regex.Match(line, @"GROUP-ID=""([^""]+)""", RegexOptions.IgnoreCase);
            var uriMatch = Regex.Match(line, @"URI=""([^""]+)""", RegexOptions.IgnoreCase);
            if (grpMatch.Success && uriMatch.Success)
            {
                string grp = grpMatch.Groups[1].Value;
                if (!audioGroups.ContainsKey(grp))
                {
                    audioGroups[grp] = ResolveUrl(baseUri, uriMatch.Groups[1].Value);
                }
            }
        }

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var quality = new StreamQuality();

                var bwMatch = Regex.Match(line, @"BANDWIDTH=(\d+)");
                if (bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, out var bw))
                {
                    quality.Bandwidth = bw;
                }

                var resMatch = Regex.Match(line, @"RESOLUTION=(\d+x\d+)");
                if (resMatch.Success)
                {
                    quality.Resolution = resMatch.Groups[1].Value;
                }

                var codecsMatch = Regex.Match(line, @"CODECS=""([^""]+)""");
                if (codecsMatch.Success)
                {
                    quality.Codecs = codecsMatch.Groups[1].Value;
                }

                var audioGrpMatch = Regex.Match(line, @"AUDIO=""([^""]+)""");
                if (audioGrpMatch.Success && audioGroups.TryGetValue(audioGrpMatch.Groups[1].Value, out var audioUrl))
                {
                    quality.AudioUrl = audioUrl;
                }

                for (int j = i + 1; j < lines.Length; j++)
                {
                    var nextLine = lines[j].Trim();
                    if (!string.IsNullOrEmpty(nextLine) && !nextLine.StartsWith("#"))
                    {
                        quality.Url = ResolveUrl(baseUri, nextLine);
                        qualities.Add(quality);
                        i = j;
                        break;
                    }
                }
            }
        }

        return qualities.OrderByDescending(q => q.Bandwidth).ToList();
    }

    internal static (List<string> Segments, int DurationSeconds) ParseMediaPlaylistWithDurationStatic(string content, Uri baseUri) => ParseMediaPlaylistWithDuration(content, baseUri);

    internal static (List<string> Segments, int DurationSeconds) ParseMediaPlaylistWithDuration(string content, Uri baseUri)
    {
        var segments = new List<string>();
        double totalDuration = 0;
        long currentByteOffset = 0;
        string? pendingByteRange = null;

        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();

            if (line.StartsWith("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase))
            {
                if (line.Contains("METHOD=SAMPLE-AES", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException("This HLS stream uses hardware DRM (SAMPLE-AES) encryption and cannot be directly downloaded.");
                }
                if (line.Contains("METHOD=AES-128", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[M3U8Parser] Notice: Detected EXT-X-KEY AES-128 encryption tag.");
                }
                continue;
            }

            // Place #EXT-X-MAP initialization segment sequentially right where it appears (supports #EXT-X-DISCONTINUITY)
            if (line.StartsWith("#EXT-X-MAP", StringComparison.OrdinalIgnoreCase))
            {
                var uriMatch = Regex.Match(line, @"URI=""([^""]+)""");
                if (uriMatch.Success)
                {
                    string mapUrl = ResolveUrl(baseUri, uriMatch.Groups[1].Value);
                    var byteMatch = Regex.Match(line, @"BYTERANGE=""(\d+)(?:@(\d+))?""");
                    if (byteMatch.Success && long.TryParse(byteMatch.Groups[1].Value, out var len) && len > 0)
                    {
                        long off = (byteMatch.Groups[2].Success && long.TryParse(byteMatch.Groups[2].Value, out var o)) ? o : 0;
                        mapUrl += $"#range={off}-{off + len - 1}";
                    }
                    if (!string.IsNullOrEmpty(mapUrl)) segments.Add(mapUrl);
                }
                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
            {
                pendingByteRange = line.Substring("#EXT-X-BYTERANGE:".Length).Trim();
            }
            else if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                var dMatch = Regex.Match(line, @"#EXTINF:([\d.]+)");
                if (dMatch.Success && double.TryParse(dMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    totalDuration += d;
                }

                for (int j = i + 1; j < lines.Length; j++)
                {
                    var nextLine = lines[j].Trim();
                    if (nextLine.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingByteRange = nextLine.Substring("#EXT-X-BYTERANGE:".Length).Trim();
                    }
                    else if (!string.IsNullOrEmpty(nextLine) && !nextLine.StartsWith("#"))
                    {
                        string segUrl = AppendByteRange(ResolveUrl(baseUri, nextLine), ref pendingByteRange, ref currentByteOffset);
                        if (!string.IsNullOrEmpty(segUrl)) segments.Add(segUrl);
                        i = j;
                        break;
                    }
                }
            }
            else if (!line.StartsWith("#") && (line.EndsWith(".ts") || line.EndsWith(".m4s") || line.EndsWith(".mp4") || line.Contains(".ts?") || line.Contains(".m4s?") || line.Contains(".mp4?")))
            {
                string segUrl = AppendByteRange(ResolveUrl(baseUri, line), ref pendingByteRange, ref currentByteOffset);
                if (!string.IsNullOrEmpty(segUrl)) segments.Add(segUrl);
            }
        }

        return (segments, (int)Math.Round(totalDuration));
    }

    private static string AppendByteRange(string segUrl, ref string? pendingByteRange, ref long currentByteOffset)
    {
        if (string.IsNullOrEmpty(segUrl) || string.IsNullOrEmpty(pendingByteRange))
            return segUrl;

        var parts = pendingByteRange.Split('@');
        if (long.TryParse(parts[0], out var len) && len > 0)
        {
            long off = (parts.Length > 1 && long.TryParse(parts[1], out var o)) ? o : currentByteOffset;
            segUrl += $"#range={off}-{off + len - 1}";
            currentByteOffset = off + len;
        }
        pendingByteRange = null;
        return segUrl;
    }

    private static string ResolveUrl(Uri baseUri, string relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute)) return string.Empty;
        string trimmed = relativeOrAbsolute.Trim();

        Uri? resolved;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absUri))
        {
            resolved = absUri;
        }
        else if (!Uri.TryCreate(baseUri, trimmed, out resolved))
        {
            return string.Empty;
        }

        string parentQuery = baseUri.Query?.TrimStart('?') ?? string.Empty;
        // Only inherit missing query tokens on same-host relative paths, and place query BEFORE any #fragment
        bool sameHostRelative = !Uri.TryCreate(trimmed, UriKind.Absolute, out _) &&
                                resolved.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase);

        if (sameHostRelative && string.IsNullOrEmpty(resolved.Query) && !string.IsNullOrEmpty(parentQuery))
        {
            var ub = new UriBuilder(resolved) { Query = parentQuery };
            return ub.Uri.ToString();
        }

        return resolved.ToString();
    }
}

