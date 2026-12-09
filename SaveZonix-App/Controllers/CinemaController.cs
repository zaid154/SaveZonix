using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Zonix.Core;

namespace Zonix.Controllers;

public class CinemaController : Controller
{
    private const int MaxM3u8ManifestBytes = 10 * 1024 * 1024;
    private static readonly HttpClient _metadataClient = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
    private static readonly HttpClient _streamProxyClient = StreamSecurityHelper.CreatePublicHttpClient(Timeout.InfiniteTimeSpan, allowAutoRedirect: false);

    [HttpGet("/cinema")]
    public async Task<IActionResult> Index(
        [FromQuery] string? url,
        [FromQuery] string? title,
        [FromQuery] string? poster,
        [FromQuery] string? quality,
        [FromQuery] string? site)
    {
        ViewData["Title"] = "CleanStream Cinema — Ad-Free Player";
        ViewData["ActiveNav"] = "Cinema";

        var rawUrl = url?.Trim() ?? "";
        var streamUrl = "";
        var streamType = "unknown";
        var videoTitle = title?.Trim() ?? "";
        var rawPoster = poster?.Trim() ?? "";
        var posterUrl = Uri.TryCreate(rawPoster, UriKind.Absolute, out var pUri) &&
                        (pUri.Scheme == Uri.UriSchemeHttp || pUri.Scheme == Uri.UriSchemeHttps)
            ? pUri.AbsoluteUri
            : "";
        var sourceSite = site?.Trim() ?? "";
        var currentQuality = string.IsNullOrWhiteSpace(quality) || quality.Equals("1080p", StringComparison.OrdinalIgnoreCase)
            ? "Best Available (4K / HD)"
            : quality.Trim();

        bool hasPlaylist = false;
        string playlistId = "";
        string playlistUrl = "";

        if (!string.IsNullOrEmpty(rawUrl))
        {
            string testUrl = rawUrl;
            if (!testUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !testUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                testUrl = "https://" + testUrl;
            }

            if (!StreamSecurityHelper.IsSafePublicDownloadUrl(testUrl, out _, allowBareYouTubeId: false))
            {
                rawUrl = "";
                streamUrl = "";
                streamType = "unknown";
                videoTitle = "Blocked or Invalid Stream URL";
            }
            else
            {
                var ytMatch = Regex.Match(testUrl, @"(?:youtu\.be\/|youtube\.com\/(?:watch\?.*v=|embed\/|v\/|shorts\/|live\/))([a-zA-Z0-9_-]{11})", RegexOptions.IgnoreCase);
                var plMatch = Regex.Match(testUrl, @"[?&]list=([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase);

                if (plMatch.Success)
                {
                    hasPlaylist = true;
                    playlistId = plMatch.Groups[1].Value;
                    playlistUrl = $"/playlist?url={Uri.EscapeDataString(testUrl)}";
                }

                if (ytMatch.Success)
                {
                    var videoId = ytMatch.Groups[1].Value;
                    streamType = "youtube";
                    streamUrl = $"https://www.youtube-nocookie.com/embed/{videoId}?autoplay=0&rel=0&enablejsapi=1";

                    if (string.IsNullOrEmpty(sourceSite) || sourceSite.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                        sourceSite = "YouTube";

                    if (string.IsNullOrEmpty(videoTitle) || videoTitle.Equals("Stream", StringComparison.OrdinalIgnoreCase) || videoTitle.Equals("Untitled Stream", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var oembedEndpoint = $"https://www.youtube.com/oembed?url=https://www.youtube.com/watch?v={videoId}&format=json";
                            var response = await _metadataClient.GetStringAsync(oembedEndpoint, HttpContext.RequestAborted);
                            using var doc = JsonDocument.Parse(response);
                            if (doc.RootElement.TryGetProperty("title", out var titleEl))
                                videoTitle = titleEl.GetString() ?? videoTitle;
                            if (doc.RootElement.TryGetProperty("author_name", out var authorEl))
                            {
                                var author = authorEl.GetString();
                                if (!string.IsNullOrEmpty(author)) sourceSite = $"YouTube • {author}";
                            }
                            if (string.IsNullOrEmpty(posterUrl) && doc.RootElement.TryGetProperty("thumbnail_url", out var thumbEl))
                            {
                                string candPoster = thumbEl.GetString() ?? "";
                                if (Uri.TryCreate(candPoster, UriKind.Absolute, out var tUri) &&
                                    (tUri.Scheme == Uri.UriSchemeHttp || tUri.Scheme == Uri.UriSchemeHttps))
                                {
                                    posterUrl = tUri.AbsoluteUri;
                                }
                            }
                        }
                        catch
                        {
                            if (string.IsNullOrEmpty(videoTitle) || videoTitle.Equals("Stream", StringComparison.OrdinalIgnoreCase))
                                videoTitle = $"YouTube Video ({videoId})";
                        }
                    }
                }
                else
                {
                    bool resolved = false;
                    try
                    {
                        var parser = new M3U8Parser(_metadataClient);
                        var analysis = await parser.ParseAsync(testUrl);

                        if (analysis != null && analysis.Qualities != null && analysis.Qualities.Count > 0)
                        {
                            var resolvedMediaUrl = analysis.Qualities[0].Url;
                            if (!string.IsNullOrEmpty(resolvedMediaUrl) &&
                                StreamSecurityHelper.IsSafePublicDownloadUrl(resolvedMediaUrl, out _, allowBareYouTubeId: false))
                            {
                                resolved = true;
                                var lowerMedia = resolvedMediaUrl.ToLowerInvariant();
                                bool isHls = lowerMedia.Contains(".m3u8") || lowerMedia.Contains("/hls/") || lowerMedia.Contains("serve_m3u8");

                                streamType = isHls ? "hls" : "direct";
                                streamUrl = $"/api/cinema/proxy-stream?url={Uri.EscapeDataString(resolvedMediaUrl)}&referer={Uri.EscapeDataString(testUrl)}";

                                if (string.IsNullOrEmpty(videoTitle) || videoTitle.Equals("Stream", StringComparison.OrdinalIgnoreCase))
                                    videoTitle = !string.IsNullOrEmpty(analysis.Title) ? analysis.Title : videoTitle;

                                if (string.IsNullOrEmpty(posterUrl) && !string.IsNullOrEmpty(analysis.ThumbnailUrl) &&
                                    Uri.TryCreate(analysis.ThumbnailUrl, UriKind.Absolute, out var thUri) &&
                                    (thUri.Scheme == Uri.UriSchemeHttp || thUri.Scheme == Uri.UriSchemeHttps))
                                {
                                    posterUrl = thUri.AbsoluteUri;
                                }

                                if (string.IsNullOrEmpty(sourceSite) || sourceSite.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                                    sourceSite = !string.IsNullOrEmpty(analysis.Platform) ? analysis.Platform : "Web Stream";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Cinema Stream Analysis Notice] {ex.Message}");
                    }

                    if (!resolved)
                    {
                        var lower = testUrl.ToLowerInvariant();
                        if (lower.Contains(".m3u8") || lower.Contains("/hls/"))
                        {
                            streamType = "hls";
                            streamUrl = $"/api/cinema/proxy-stream?url={Uri.EscapeDataString(testUrl)}";
                        }
                        else if (lower.EndsWith(".mp4") || lower.Contains(".mp4?") || lower.Contains("/videos/"))
                        {
                            streamType = "direct";
                            streamUrl = $"/api/cinema/proxy-stream?url={Uri.EscapeDataString(testUrl)}";
                        }
                        else
                        {
                            streamType = "embed";
                            streamUrl = testUrl;
                        }

                        if (string.IsNullOrEmpty(sourceSite) || sourceSite.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Uri.TryCreate(testUrl, UriKind.Absolute, out var uri))
                            {
                                var host = uri.Host;
                                if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                                    host = host.Substring(4);

                                sourceSite = string.IsNullOrEmpty(host)
                                    ? "Web Video Stream"
                                    : char.ToUpper(host[0]) + host.Substring(1);
                            }
                            else
                            {
                                sourceSite = "Web Video Stream";
                            }
                        }
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(videoTitle))
        {
            videoTitle = "CleanStream Video";
        }

        ViewData["StreamUrl"] = streamUrl;
        ViewData["OriginalUrl"] = rawUrl;
        ViewData["StreamType"] = streamType;
        ViewData["VideoTitle"] = videoTitle;
        ViewData["PosterUrl"] = posterUrl;
        ViewData["Quality"] = currentQuality;
        ViewData["SourceSite"] = sourceSite;
        ViewData["HasPlaylist"] = hasPlaylist;
        ViewData["PlaylistId"] = playlistId;
        ViewData["PlaylistUrl"] = playlistUrl;

        return View();
    }

    [HttpGet("/api/cinema/proxy-stream")]
    public async Task<IActionResult> ProxyStream([FromQuery] string url, [FromQuery] string? referer)
    {
        if (!StreamSecurityHelper.IsTrustedLocalOrigin(Request.Headers.Origin, Request.Host.Value))
            return Forbid();

        string? urlErr = null;
        if (string.IsNullOrWhiteSpace(url) ||
            !StreamSecurityHelper.IsSafePublicDownloadUrl(url, out urlErr, allowBareYouTubeId: false) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var targetUri))
        {
            return BadRequest(urlErr ?? "Invalid or restricted stream URL");
        }

        try
        {
            string? sanitizedReferer = null;
            if (!string.IsNullOrWhiteSpace(referer) &&
                StreamSecurityHelper.IsSafePublicDownloadUrl(referer, out _, allowBareYouTubeId: false))
            {
                sanitizedReferer = referer.Trim();
            }

            string? rangeHeader = null;
            if (Request.Headers.TryGetValue("Range", out var rangeVal))
            {
                string rStr = rangeVal.ToString();
                if (Regex.IsMatch(rStr, @"^bytes=\d*-\d*$"))
                    rangeHeader = rStr;
            }

            var candidateReferers = StreamSecurityHelper.GetCandidateReferers(targetUri, sanitizedReferer);
            string? firstReferer = candidateReferers.Count > 0 && !string.IsNullOrEmpty(candidateReferers[0])
                ? candidateReferers[0]
                : null;

            var response = await StreamSecurityHelper.SendPublicWithSafeRedirectsAsync(
                _streamProxyClient,
                uri =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36");
                    if (rangeHeader != null) req.Headers.TryAddWithoutValidation("Range", rangeHeader);
                    if (firstReferer != null) req.Headers.TryAddWithoutValidation("Referer", firstReferer);
                    return req;
                },
                targetUri,
                HttpCompletionOption.ResponseHeadersRead,
                HttpContext.RequestAborted);

            if (!response.IsSuccessStatusCode)
            {
                int statusCode = (int)response.StatusCode;
                response.Dispose();
                return StatusCode(statusCode, $"Upstream media returned HTTP {statusCode}.");
            }

            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            bool isM3u8 = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                          contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

            if (isM3u8)
            {
                try
                {
                    if (response.Content.Headers.ContentLength is > MaxM3u8ManifestBytes)
                        return StatusCode(StatusCodes.Status413PayloadTooLarge, "Manifest exceeds 10 MB limit.");

                    await using var rawStream = await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[16384];
                    int read;
                    while ((read = await rawStream.ReadAsync(buf.AsMemory(0, buf.Length), HttpContext.RequestAborted)) > 0)
                    {
                        if (ms.Length + read > MaxM3u8ManifestBytes)
                            return StatusCode(StatusCodes.Status413PayloadTooLarge, "Manifest exceeds 10 MB limit.");
                        ms.Write(buf, 0, read);
                    }

                    string manifestText = Encoding.UTF8.GetString(ms.ToArray());
                    var baseUri = new Uri(targetUri, ".");
                    string refererSuffix = !string.IsNullOrEmpty(sanitizedReferer)
                        ? $"&referer={Uri.EscapeDataString(sanitizedReferer)}"
                        : "";

                    var lines = manifestText.Split('\n');
                    var sb = new StringBuilder();

                    foreach (var rawLine in lines)
                    {
                        var line = rawLine.Trim();
                        if (string.IsNullOrEmpty(line))
                        {
                            sb.AppendLine(rawLine);
                            continue;
                        }

                        if (line.StartsWith("#"))
                        {
                            if (line.Contains("URI=\""))
                            {
                                var rewrittenLine = Regex.Replace(line, "URI=\"([^\"]+)\"", m =>
                                {
                                    var subUrl = m.Groups[1].Value;
                                    var resolved = Uri.TryCreate(subUrl, UriKind.Absolute, out var abs)
                                        ? abs.ToString()
                                        : new Uri(baseUri, subUrl).ToString();
                                    return $"URI=\"/api/cinema/proxy-stream?url={Uri.EscapeDataString(resolved)}{refererSuffix}\"";
                                });
                                sb.AppendLine(rewrittenLine);
                            }
                            else
                            {
                                sb.AppendLine(rawLine);
                            }
                        }
                        else
                        {
                            var resolved = Uri.TryCreate(line, UriKind.Absolute, out var abs)
                                ? abs.ToString()
                                : new Uri(baseUri, line).ToString();
                            sb.AppendLine($"/api/cinema/proxy-stream?url={Uri.EscapeDataString(resolved)}{refererSuffix}");
                        }
                    }

                    return Content(sb.ToString(), "application/vnd.apple.mpegurl");
                }
                finally
                {
                    response.Dispose();
                }
            }

            HttpContext.Response.RegisterForDispose(response);

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                Response.StatusCode = (int)HttpStatusCode.PartialContent;
                if (response.Content.Headers.ContentRange != null)
                {
                    Response.Headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();
                }
            }
            if (response.Content.Headers.ContentLength.HasValue)
            {
                Response.ContentLength = response.Content.Headers.ContentLength.Value;
            }
            Response.Headers["Accept-Ranges"] = "bytes";

            var stream = await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
            return File(stream, contentType);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Cinema Stream Proxy Error] {ex.Message}");
            return StatusCode(502, $"Proxy error: {ex.Message}");
        }
    }
}
