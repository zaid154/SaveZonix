using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SaveZonix.Core;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Data;
using StreamHelper.Services;
using YoutubeExplode.Videos.Streams;
using Zonix.Core;

namespace SaveZonix.Endpoints;

public static class DownloadEndpoints
{
    private static readonly HttpClient _cloudTelemetryClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    public static WebApplication MapDownloadEndpoints(this WebApplication app)
    {
        // 1. Analyze Stream / Webpage API
        app.MapPost("/api/analyze", async (AnalyzeRequest req, IDownloadAnalyticsService analyticsService, CancellationToken ct) =>
        {
            string? urlErr = null;
            if (string.IsNullOrWhiteSpace(req?.Url) ||
                !StreamSecurityHelper.IsSafePublicDownloadUrl(req.Url, out urlErr, allowBareYouTubeId: true))
            {
                return Results.BadRequest(new { success = false, message = urlErr ?? "Please provide a valid stream or webpage URL." });
            }

            try
            {
                using var httpClient = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromSeconds(30), allowAutoRedirect: false);
                var parser = new M3U8Parser(httpClient);
                var result = await parser.ParseAsync(req.Url.Trim());
                var platformSettings = await analyticsService.GetSettingsAsync();

                if (result.IsMaster && result.Qualities.Count > 0 && result.TotalSegments == 0)
                {
                    try
                    {
                        string qUrl = result.Qualities[0].Url;
                        if (StreamSecurityHelper.IsSafePublicDownloadUrl(qUrl, out _, allowBareYouTubeId: false))
                        {
                            var previewMedia = await parser.ParseAsync(qUrl);
                            result.TotalSegments = previewMedia.TotalSegments;
                            if (result.DurationSeconds == 0) result.DurationSeconds = previewMedia.DurationSeconds;
                            foreach (var q in result.Qualities) q.DurationSeconds = result.DurationSeconds;
                        }
                    }
                    catch { }
                }

                string proxiedThumb = !string.IsNullOrEmpty(result.ThumbnailUrl) &&
                                      StreamSecurityHelper.IsSafePublicDownloadUrl(result.ThumbnailUrl, out _, allowBareYouTubeId: false)
                    ? $"/api/proxy-image?url={Uri.EscapeDataString(result.ThumbnailUrl)}"
                    : "";

                return Results.Ok(new
                {
                    success = true,
                    isMaster = result.IsMaster,
                    isDirectMediaFile = result.IsDirectMediaFile,
                    isLiveStream = result.IsLiveStream,
                    title = result.Title,
                    description = result.Description,
                    thumbnailUrl = proxiedThumb,
                    rawThumbnailUrl = result.ThumbnailUrl,
                    durationSeconds = result.DurationSeconds,
                    formattedDuration = result.FormattedDuration,
                    platform = result.Platform,
                    defaultQuality = platformSettings.DefaultDownloadQuality,
                    requiresBrowserContext = result.RequiresBrowserContext,
                    statusMessage = result.StatusMessage,
                    qualities = result.Qualities.Select(q => new
                    {
                        q.Resolution,
                        q.Bandwidth,
                        q.Codecs,
                        q.Url,
                        q.AudioUrl,
                        q.DisplayName,
                        q.EstimatedSizeBytes,
                        q.FormattedEstimatedSize,
                        q.IsDirectFile
                    }),
                    totalSegments = result.TotalSegments
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { success = false, message = ex.Message });
            }
        });

        // 2. Start Parallel Multi-Threaded Download API
        app.MapPost("/api/download", async (HttpContext httpContext, DownloadRequest req, IServiceScopeFactory scopeFactory, IDownloadAnalyticsService analyticsService, IConfiguration config) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(httpContext.Request.Headers.Origin, httpContext.Request.Host.Value))
                return Results.Forbid();

            if (req == null || string.IsNullOrWhiteSpace(req.StreamUrl))
                return Results.BadRequest(new { message = "Stream URL is required." });

            // Never trust spoofable X-Forwarded-For headers on desktop
            string clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            bool isAuthenticated = httpContext.User.Identity?.IsAuthenticated == true;

            if (!isAuthenticated)
            {
                bool canDownload = await analyticsService.CanGuestDownloadAsync(clientIp);
                if (!canDownload)
                {
                    var settings = await analyticsService.GetSettingsAsync();
                    return Results.BadRequest(new
                    {
                        success = false,
                        requireAuth = true,
                        message = settings.AllowGuestDownloads
                            ? $"Daily guest download limit reached ({settings.GuestDailyDownloadLimit}/{settings.GuestDailyDownloadLimit}). Please sign in to continue unlimited high-speed downloads."
                            : "Guest downloads are currently disabled. Please sign in or create an account to download."
                    });
                }
            }

            if (!StreamSecurityHelper.IsSafePublicDownloadUrl(req.StreamUrl, out var urlSecurityError))
                return Results.BadRequest(new { success = false, message = urlSecurityError ?? "Restricted target URL." });

            if (!string.IsNullOrEmpty(req.AudioUrl) && !StreamSecurityHelper.IsSafePublicDownloadUrl(req.AudioUrl, out var audioSecurityError))
                return Results.BadRequest(new { success = false, message = audioSecurityError ?? "Restricted audio stream URL." });

            if (!MediaHelper.TryResolveConfinedSubfolder(req.DestinationFolder, out string downloadsFolder))
                return Results.BadRequest(new { success = false, message = "DestinationFolder must stay within SaveZonix Downloads directory." });

            if (!isAuthenticated)
            {
                await analyticsService.RecordGuestDownloadAsync(clientIp);
            }

            string clientTaskId = req.TaskId?.Trim() ?? "";
            string taskId;
            using (var preScope = scopeFactory.CreateScope())
            {
                var preHistory = preScope.ServiceProvider.GetService<IDownloadHistoryService>();
                bool exists = false;
                if (!string.IsNullOrWhiteSpace(clientTaskId))
                {
                    if (DownloadTaskManager.GetTask(clientTaskId) != null)
                        exists = true;
                    else if (preHistory != null)
                    {
                        try { exists = (await preHistory.GetDownloadByIdAsync(clientTaskId)) != null; } catch { }
                    }
                }

                taskId = (!string.IsNullOrWhiteSpace(clientTaskId) && !exists)
                    ? clientTaskId
                    : ("dl_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..8]);
            }

            int concurrency = Math.Clamp(req.Concurrency, 1, 256);
            var cts = new CancellationTokenSource();

            string? currentUserId = isAuthenticated ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) : null;
            string? currentUserEmail = isAuthenticated ? (httpContext.User.FindFirstValue(ClaimTypes.Email) ?? httpContext.User.Identity?.Name) : null;
            string effectiveEmail = !string.IsNullOrEmpty(currentUserEmail)
                ? currentUserEmail
                : (isAuthenticated ? (httpContext.User.Identity?.Name ?? "User") : $"Guest ({clientIp})");

            string pageUrl = !string.IsNullOrEmpty(req.OriginalPageUrl) &&
                             StreamSecurityHelper.IsSafePublicDownloadUrl(req.OriginalPageUrl, out _)
                ? req.OriginalPageUrl
                : req.StreamUrl;

            string videoTitle = !string.IsNullOrEmpty(req.Title) ? req.Title : (!string.IsNullOrEmpty(req.FileName) ? req.FileName : "High-Definition Video Stream");
            videoTitle = MediaHelper.FormatEpisodeTitle(videoTitle, pageUrl);
            string platform = !string.IsNullOrEmpty(req.Platform) ? req.Platform : "Web Stream";
            string quality = !string.IsNullOrEmpty(req.Quality) ? req.Quality : "1080p Full HD";
            string thumbnailUrl = req.ThumbnailUrl ?? "";
            if (string.IsNullOrWhiteSpace(thumbnailUrl))
            {
                var ytThumbMatch = Regex.Match(pageUrl, @"(?:youtu\.be\/|v=|\/embed\/|\/v\/|\/shorts\/|\/live\/)([a-zA-Z0-9_-]{11})");
                if (ytThumbMatch.Success)
                {
                    thumbnailUrl = $"https://i.ytimg.com/vi/{ytThumbMatch.Groups[1].Value}/hqdefault.jpg";
                    req.ThumbnailUrl = thumbnailUrl;
                }
            }

            string safeBaseName = MediaHelper.SanitizeFileName(req.FileName);
            var (_, _, epTag) = MediaHelper.ExtractSeasonAndEpisode(pageUrl);
            if (!string.IsNullOrEmpty(epTag) && !safeBaseName.Contains(epTag, StringComparison.OrdinalIgnoreCase))
            {
                string ext = Path.GetExtension(safeBaseName);
                string baseNoExt = Path.GetFileNameWithoutExtension(safeBaseName);
                var qMatch = Regex.Match(baseNoExt, @"(?<name>.+?)(?<qual>_\d+p(?:_[\w]+)?)$", RegexOptions.IgnoreCase);
                safeBaseName = qMatch.Success
                    ? $"{qMatch.Groups["name"].Value}_{epTag}{qMatch.Groups["qual"].Value}{ext}"
                    : $"{baseNoExt}_{epTag}{ext}";
            }

            var state = new DownloadTaskState
            {
                TaskId = taskId,
                UserId = currentUserId,
                FileName = safeBaseName,
                Title = videoTitle,
                ThumbnailUrl = req.ThumbnailUrl ?? "",
                Platform = platform,
                Quality = quality,
                Concurrency = concurrency,
                ActiveThreads = concurrency,
                EstimatedTotalBytes = req.EstimatedSizeBytes,
                Cts = cts
            };
            DownloadTaskManager.RegisterTask(taskId, state);

            string userAgent = httpContext.Request.Headers.UserAgent.ToString();
            string deviceType = userAgent.Contains("Mobile") || userAgent.Contains("Android") || userAgent.Contains("iPhone") ? "Mobile" : "Desktop";
            string browser = userAgent.Contains("Chrome") ? "Chrome" : userAgent.Contains("Safari") ? "Safari" : userAgent.Contains("Firefox") ? "Firefox" : "Browser";
            string os = userAgent.Contains("Windows") ? "Windows" : userAgent.Contains("Android") ? "Android" : (userAgent.Contains("iPhone") || userAgent.Contains("Mac")) ? "Apple OS" : "Linux";
            bool enableCloudTelemetry = string.Equals(config["CloudSync:ReportDownloads"], "true", StringComparison.OrdinalIgnoreCase);

            _ = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                using var scope = scopeFactory.CreateScope();
                var historyService = scope.ServiceProvider.GetService<IDownloadHistoryService>();
                var scopedAnalytics = scope.ServiceProvider.GetRequiredService<IDownloadAnalyticsService>();
                var adminSettings = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
                string tempDirectory = Path.Combine(Path.GetTempPath(), "SaveZonix_" + taskId);
                bool historyTerminalWritten = false;

                try
                {
                    using var httpClient = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromMinutes(10), allowAutoRedirect: false);
                    var downloader = new ParallelDownloader(httpClient)
                    {
                        StrictCdnMaxThreads = await adminSettings.GetStrictCdnMaxThreadsAsync(),
                        OpenCdnMaxThreads = await adminSettings.GetMaxThreadsAsync(),
                        StrictCdnDomains = await adminSettings.GetSettingAsync("StrictCdnDomains", "phncdn,pornhub,xhpingcdn,xhcdn,xhamster,okxxx,ok.xxx,phcdn,spankbang,sb-cd,mat6tube,pvvstream,xnxx,xnxx-cdn,xvideos,xvideos-cdn,pixelflix,pron.click,freefuckvidz,freepornvideo")
                    };

                    if (!Directory.Exists(downloadsFolder)) Directory.CreateDirectory(downloadsFolder);

                    string reqFmt = req.Format?.Trim() ?? "";
                    string targetExt = (reqFmt.Equals("MP3", StringComparison.OrdinalIgnoreCase) || safeBaseName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) ? ".mp3"
                        : (reqFmt.Equals("M4A", StringComparison.OrdinalIgnoreCase) || safeBaseName.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) ? ".m4a"
                        : (reqFmt.Equals("WEBM", StringComparison.OrdinalIgnoreCase) || safeBaseName.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) ? ".webm"
                        : ".mp4";

                    if (string.IsNullOrWhiteSpace(safeBaseName) || safeBaseName.Equals(targetExt, StringComparison.OrdinalIgnoreCase))
                    {
                        safeBaseName = "SaveZonix_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + targetExt;
                    }
                    else
                    {
                        string currentExt = Path.GetExtension(safeBaseName);
                        bool hasKnownMediaExt = currentExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                                                currentExt.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
                                                currentExt.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
                                                currentExt.Equals(".webm", StringComparison.OrdinalIgnoreCase) ||
                                                currentExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
                        safeBaseName = hasKnownMediaExt
                            ? Path.GetFileNameWithoutExtension(safeBaseName) + targetExt
                            : safeBaseName + targetExt;
                    }

                    state.FileName = safeBaseName;
                    string outputFilePath = MediaHelper.GetAvailableUniqueFilePath(downloadsFolder, safeBaseName);
                    string tempMergedFile = Path.Combine(tempDirectory, "merged_" + Guid.NewGuid().ToString("N") + targetExt);

                    var progress = new Progress<DownloadProgressReport>(p => ApplyProgress(state, p));

                    if (historyService != null)
                    {
                        try
                        {
                            await historyService.CreateOrUpdateDownloadAsync(
                                taskId, currentUserId, currentUserEmail, currentUserEmail?.Split('@')[0] ?? "Anonymous",
                                pageUrl, videoTitle, safeBaseName, req.ThumbnailUrl, platform,
                                targetExt is ".mp3" or ".m4a" ? "Audio" : "Video", targetExt.TrimStart('.').ToUpperInvariant(),
                                quality, targetExt is ".mp3" ? "MP3 320k" : (targetExt is ".m4a" ? "AAC 256k" : "Probing..."), req.DurationSeconds, req.EstimatedSizeBytes, concurrency, "Adaptive Parallel");
                        }
                        catch { }
                    }

                    // Pixelflix page URL fallback resolution with post-extraction SSRF re-validation
                    if (req.StreamUrl.Contains("pixelflix.cc", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var pfParser = new M3U8Parser(httpClient);
                            var pfRes = await pfParser.ParseAsync(req.StreamUrl);
                            if (pfRes != null && pfRes.Qualities.Count > 0 && !pfRes.RequiresBrowserContext)
                            {
                                var matchedQuality = pfRes.Qualities.FirstOrDefault(q => !string.IsNullOrEmpty(req.Quality) && q.Resolution.Contains(req.Quality, StringComparison.OrdinalIgnoreCase))
                                                     ?? pfRes.Qualities[0];
                                if (StreamSecurityHelper.IsSafePublicDownloadUrl(matchedQuality.Url, out _, allowBareYouTubeId: false))
                                {
                                    req.StreamUrl = matchedQuality.Url;
                                    req.IsDirectFile = matchedQuality.IsDirectFile;
                                    if (req.DurationSeconds == 0 && pfRes.DurationSeconds > 0)
                                        req.DurationSeconds = pfRes.DurationSeconds;
                                    if (string.IsNullOrEmpty(req.ThumbnailUrl) && !string.IsNullOrEmpty(pfRes.ThumbnailUrl))
                                        req.ThumbnailUrl = pfRes.ThumbnailUrl;
                                }
                            }
                        }
                        catch { }
                    }

                    const int maxValidationRetries = 2;
                    int currentAttempt = 0;
                    MediaValidationResult? finalValidation = null;

                    while (currentAttempt <= maxValidationRetries && !cts.Token.IsCancellationRequested)
                    {
                        currentAttempt++;
                        if (currentAttempt > 1)
                        {
                            state.Status = $"Retrying download (Attempt {currentAttempt}/{maxValidationRetries + 1})...";
                            if (historyService != null)
                                await historyService.MarkRetryingAsync(taskId, currentAttempt - 1, finalValidation?.ErrorReason ?? "Integrity check failed");
                            await Task.Delay(500, cts.Token);
                        }

                        if (!Directory.Exists(tempDirectory)) Directory.CreateDirectory(tempDirectory);

                        bool stepSucceeded = true;

                        if (!string.IsNullOrEmpty(req.AudioUrl) && req.IsDirectFile)
                        {
                            state.Status = "Downloading High-Def Video & Audio Streams (Parallel)...";
                            string videoTempDir = Path.Combine(tempDirectory, "video_stream");
                            string audioTempDir = Path.Combine(tempDirectory, "audio_stream");
                            Directory.CreateDirectory(videoTempDir);
                            Directory.CreateDirectory(audioTempDir);

                            string tempVideo = Path.Combine(tempDirectory, "video.mp4");
                            string tempAudio = Path.Combine(tempDirectory, "audio.mp4");

                            long videoBytes = 0, audioBytes = 0, confVid = 0, confAud = 0;
                            var audioProgress = new Progress<DownloadProgressReport>(ap =>
                            {
                                Interlocked.Exchange(ref audioBytes, ap.TotalBytesDownloaded);
                                if (ap.EstimatedTotalBytes > 0) Interlocked.Exchange(ref confAud, ap.EstimatedTotalBytes);
                            });

                            var combinedVideoProgress = new Progress<DownloadProgressReport>(vp =>
                            {
                                Interlocked.Exchange(ref videoBytes, vp.TotalBytesDownloaded);
                                if (vp.EstimatedTotalBytes > 0) Interlocked.Exchange(ref confVid, vp.EstimatedTotalBytes);

                                long curTot = Interlocked.Read(ref videoBytes) + Interlocked.Read(ref audioBytes);
                                long totTgt = (confVid > 0 && confAud > 0) ? (confVid + confAud) : (req.EstimatedSizeBytes > 0 ? req.EstimatedSizeBytes : vp.EstimatedTotalBytes);

                                state.Percentage = totTgt > 0 ? Math.Min(100.0, Math.Round((double)curTot / totTgt * 100.0, 1)) : vp.Percentage;
                                state.SpeedMBps = vp.SpeedMBps;
                                state.PeakSpeedMBps = vp.PeakSpeedMBps;
                                state.DownloadedSegments = vp.DownloadedSegments;
                                state.TotalSegments = vp.TotalSegments;
                                state.TotalBytesDownloaded = curTot;
                                state.EstimatedTotalBytes = totTgt;
                                state.ElapsedSeconds = vp.Elapsed.TotalSeconds;
                                state.EstimatedSecondsRemaining = vp.EstimatedTimeRemaining.TotalSeconds;
                                state.ActiveThreads = vp.ActiveThreads;
                                state.Status = vp.Status;
                                DownloadTaskManager.NormalizeTelemetryNumbers(state);
                            });

                            var videoTask = downloader.DownloadDirectFileAsync(req.StreamUrl, videoTempDir, 0, Math.Clamp(concurrency, 12, 32), combinedVideoProgress, cts.Token);
                            var audioTask = downloader.DownloadDirectFileAsync(req.AudioUrl, audioTempDir, 0, Math.Clamp(concurrency / 2, 8, 16), audioProgress, cts.Token);
                            await Task.WhenAll(videoTask, audioTask);

                            if (!await SegmentMerger.MergeSegmentsAsync(await videoTask, tempVideo, videoTempDir) ||
                                !await SegmentMerger.MergeSegmentsAsync(await audioTask, tempAudio, audioTempDir))
                            {
                                finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Video or audio stream failed to download." };
                                stepSucceeded = false;
                            }
                            else
                            {
                                state.Status = "Muxing High-Def Video + Audio Container...";
                                state.IsMerging = true;
                                var muxSw = Stopwatch.StartNew();
                                bool muxed = await MediaHelper.MuxVideoAndAudioAsync(tempVideo, tempAudio, tempMergedFile, cts.Token);
                                muxSw.Stop();
                                state.MergeSeconds = muxSw.Elapsed.TotalSeconds;

                                if (!muxed || !File.Exists(tempMergedFile))
                                {
                                    finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Unable to mux video and audio streams." };
                                    stepSucceeded = false;
                                }
                            }
                        }
                        else
                        {
                            bool isYouTubeUrl = req.StreamUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                                                req.StreamUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                                                Regex.IsMatch(req.StreamUrl.Trim(), @"^[a-zA-Z0-9_-]{11}$");

                            if (isYouTubeUrl)
                            {
                                state.Status = "Resolving YouTube Media Streams...";
                                var ytMatch = Regex.Match(req.StreamUrl, @"(?:v=|youtu\.be\/|embed\/|shorts\/|live\/|\/v\/|^)([a-zA-Z0-9_-]{11})");
                                string videoId = ytMatch.Success ? ytMatch.Groups[1].Value : req.StreamUrl.Trim();

                                var ytClient = YouTubeClientFactory.SharedClient;
                                var manifest = await ytClient.Videos.Streams.GetManifestAsync(videoId, cts.Token);

                                bool isAudioRequest = targetExt is ".mp3" or ".m4a" || string.Equals(reqFmt, "MP3", StringComparison.OrdinalIgnoreCase);
                                if (isAudioRequest)
                                {
                                    state.Status = "Downloading YouTube Audio Track...";
                                    var audioStreams = manifest.GetAudioOnlyStreams().ToList();
                                    var bestAudio = targetExt == ".m4a"
                                        ? (audioStreams.Where(s => s.Container == Container.Mp4).OrderByDescending(s => s.Bitrate).FirstOrDefault() ?? audioStreams.OrderByDescending(s => s.Bitrate).FirstOrDefault())
                                        : audioStreams.OrderByDescending(s => s.Bitrate).FirstOrDefault();

                                    if (bestAudio == null)
                                        throw new Exception("No audio stream found for YouTube video.");

                                    string tempRawAudio = Path.Combine(tempDirectory, "audio_raw.bin");
                                    string audioTempDir = Path.Combine(tempDirectory, "audio_chunks");
                                    var chunks = await downloader.DownloadDirectFileAsync(bestAudio.Url, audioTempDir, bestAudio.Size.Bytes, Math.Clamp(concurrency, 8, 16), progress, cts.Token);
                                    if (!await SegmentMerger.MergeSegmentsAsync(chunks, tempRawAudio, audioTempDir) || !File.Exists(tempRawAudio))
                                    {
                                        finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Failed to download audio stream." };
                                        stepSucceeded = false;
                                    }
                                    else if (targetExt == ".mp3")
                                    {
                                        state.Status = "Extracting High-Quality MP3 (320 kbps)...";
                                        state.IsMerging = true;
                                        bool extracted = await MediaHelper.ExtractAudioAsync(tempRawAudio, tempMergedFile, "320k", "mp3", cts.Token);
                                        if (!extracted || !File.Exists(tempMergedFile))
                                        {
                                            finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "FFmpeg failed to transcode MP3 audio." };
                                            stepSucceeded = false;
                                        }
                                    }
                                    else if (bestAudio.Container == Container.Mp4 && targetExt == ".m4a")
                                    {
                                        File.Move(tempRawAudio, tempMergedFile, true);
                                    }
                                    else
                                    {
                                        bool extracted = await MediaHelper.ExtractAudioAsync(tempRawAudio, tempMergedFile, "256k", "m4a", cts.Token);
                                        if (!extracted || !File.Exists(tempMergedFile))
                                        {
                                            finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "FFmpeg failed to extract M4A audio." };
                                            stepSucceeded = false;
                                        }
                                    }
                                }
                                else
                                {
                                    state.Status = "Analyzing YouTube Video Quality Streams...";
                                    var allVideoStreams = manifest.GetVideoStreams().ToList();
                                    IVideoStreamInfo? videoStream = null;

                                    if (!string.IsNullOrWhiteSpace(req.Quality) && !req.Quality.Equals("Best", StringComparison.OrdinalIgnoreCase))
                                    {
                                        string qNorm = req.Quality.Trim().ToUpperInvariant();
                                        int? targetH = qNorm switch
                                        {
                                            "BEST" or "HIGHEST" or "AUTO" => null,
                                            "8K" or "4320P" or "4320" => 4320,
                                            "4K" or "2160P" or "2160" => 2160,
                                            "2K" or "1440P" or "1440" => 1440,
                                            "1080P" or "1080" => 1080,
                                            "720P" or "720" => 720,
                                            "480P" or "480" => 480,
                                            "360P" or "360" => 360,
                                            _ => int.TryParse(Regex.Match(qNorm, @"\d+").Value, out int parsedH) ? parsedH : null
                                        };
                                        if (targetH.HasValue)
                                        {
                                            // Prioritize exact height + highest bitrate FIRST before container so VP9 4K/8K beats low-bitrate AV1
                                            videoStream = allVideoStreams
                                                .Where(s => s.VideoQuality.MaxHeight == targetH.Value)
                                                .OrderByDescending(s => s.Bitrate)
                                                .ThenByDescending(s => s.Container == Container.Mp4 ? 1 : 0)
                                                .FirstOrDefault()
                                                ?? allVideoStreams
                                                    .Where(s => s.VideoQuality.MaxHeight <= targetH.Value)
                                                    .OrderByDescending(s => s.VideoQuality.MaxHeight)
                                                    .ThenByDescending(s => s.Bitrate)
                                                    .ThenByDescending(s => s.Container == Container.Mp4 ? 1 : 0)
                                                    .FirstOrDefault();
                                        }
                                    }
                                    videoStream ??= allVideoStreams
                                        .OrderByDescending(s => s.VideoQuality.MaxHeight)
                                        .ThenByDescending(s => s.Bitrate)
                                        .ThenByDescending(s => s.Container == Container.Mp4 ? 1 : 0)
                                        .FirstOrDefault();

                                    if (videoStream == null)
                                        throw new Exception("No video stream found for YouTube video.");

                                    if (videoStream is MuxedStreamInfo muxed)
                                    {
                                        state.Status = $"Downloading YouTube {videoStream.VideoQuality.Label} Stream...";
                                        string muxTempDir = Path.Combine(tempDirectory, "muxed_chunks");
                                        var chunks = await downloader.DownloadDirectFileAsync(muxed.Url, muxTempDir, muxed.Size.Bytes, Math.Clamp(concurrency, 12, 32), progress, cts.Token);
                                        if (!await SegmentMerger.MergeSegmentsAsync(chunks, tempMergedFile, muxTempDir) || !File.Exists(tempMergedFile))
                                        {
                                            finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Failed to download YouTube stream." };
                                            stepSucceeded = false;
                                        }
                                    }
                                    else
                                    {
                                        // Always prefer highest-bitrate native AAC (.mp4) audio stream first; fall back to best Opus/WebM audio only if absent
                                        var allAudio = manifest.GetAudioOnlyStreams().ToList();
                                        var bestAudio = allAudio
                                            .Where(s => s.Container == Container.Mp4)
                                            .OrderByDescending(s => s.Bitrate)
                                            .FirstOrDefault() ?? allAudio.OrderByDescending(s => s.Bitrate).FirstOrDefault();

                                        state.Status = $"Downloading YouTube {videoStream.VideoQuality.Label} + Audio (Parallel)...";
                                        string vidTempDir = Path.Combine(tempDirectory, "yt_vid_chunks");
                                        string audTempDir = Path.Combine(tempDirectory, "yt_aud_chunks");
                                        string ytVidExt = videoStream.Container == Container.WebM ? ".webm" : ".mp4";
                                        string ytAudExt = bestAudio?.Container == Container.WebM ? ".webm" : ".mp4";
                                        string tempYtVid = Path.Combine(tempDirectory, "yt_vid" + ytVidExt);
                                        string tempYtAud = Path.Combine(tempDirectory, "yt_aud" + ytAudExt);

                                        long vidSize = videoStream.Size.Bytes;
                                        long audSize = bestAudio?.Size.Bytes ?? 0;
                                        long totalYtBytes = vidSize + audSize;

                                        long vidDownloaded = 0, audDownloaded = 0;
                                        var vidProg = new Progress<DownloadProgressReport>(vp =>
                                        {
                                            Interlocked.Exchange(ref vidDownloaded, vp.TotalBytesDownloaded);
                                            long cur = Interlocked.Read(ref vidDownloaded) + Interlocked.Read(ref audDownloaded);
                                            state.Percentage = totalYtBytes > 0 ? Math.Min(100.0, Math.Round((double)cur / totalYtBytes * 100.0, 1)) : vp.Percentage;
                                            state.SpeedMBps = vp.SpeedMBps;
                                            state.PeakSpeedMBps = vp.PeakSpeedMBps;
                                            state.TotalBytesDownloaded = cur;
                                            state.EstimatedTotalBytes = totalYtBytes;
                                            state.Status = vp.Status;
                                            DownloadTaskManager.NormalizeTelemetryNumbers(state);
                                        });
                                        var audProg = new Progress<DownloadProgressReport>(ap =>
                                        {
                                            Interlocked.Exchange(ref audDownloaded, ap.TotalBytesDownloaded);
                                        });

                                        var vTask = downloader.DownloadDirectFileAsync(videoStream.Url, vidTempDir, vidSize, Math.Clamp(concurrency, 12, 32), vidProg, cts.Token);
                                        var aTask = bestAudio != null
                                            ? downloader.DownloadDirectFileAsync(bestAudio.Url, audTempDir, audSize, Math.Clamp(concurrency / 2, 8, 16), audProg, cts.Token)
                                            : Task.FromResult(new List<SegmentItem>());

                                        await Task.WhenAll(vTask, aTask);

                                        if (!await SegmentMerger.MergeSegmentsAsync(await vTask, tempYtVid, vidTempDir))
                                        {
                                            finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Failed to merge YouTube video stream." };
                                            stepSucceeded = false;
                                        }
                                        else if (bestAudio != null && await SegmentMerger.MergeSegmentsAsync(await aTask, tempYtAud, audTempDir))
                                        {
                                            state.Status = "Muxing YouTube Video & Audio Container...";
                                            state.IsMerging = true;
                                            bool muxedOk = await MediaHelper.MuxVideoAndAudioAsync(tempYtVid, tempYtAud, tempMergedFile, cts.Token);
                                            if (!muxedOk || !File.Exists(tempMergedFile))
                                            {
                                                finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "FFmpeg failed to mux YouTube video and audio." };
                                                stepSucceeded = false;
                                            }
                                        }
                                        else
                                        {
                                            File.Move(tempYtVid, tempMergedFile, true);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                bool isDirect = req.IsDirectFile && !req.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) && !req.StreamUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase);
                                if (isDirect) isDirect = await CheckIsDirectStreamAsync(httpClient, req.StreamUrl, cts.Token);

                                if (isDirect)
                                {
                                    string directTempDir = Path.Combine(tempDirectory, "direct_chunks");
                                    var chunks = await downloader.DownloadDirectFileAsync(req.StreamUrl, directTempDir, req.EstimatedSizeBytes, Math.Clamp(concurrency, 12, 32), progress, cts.Token);
                                    if (!await SegmentMerger.MergeSegmentsAsync(chunks, tempMergedFile, directTempDir) || !File.Exists(tempMergedFile))
                                    {
                                        finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Direct media stream failed to download completely." };
                                        stepSucceeded = false;
                                    }
                                }
                                else if (req.StreamUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
                                {
                                    state.Status = "Streaming Adaptive DASH Container via FFmpeg...";
                                    state.IsMerging = true;

                                    string videoMap = "0:v:0?";
                                    if (!string.IsNullOrEmpty(req.Quality) && req.Quality.Contains("720", StringComparison.OrdinalIgnoreCase)) videoMap = "0:v:1?";
                                    else if (!string.IsNullOrEmpty(req.Quality) && req.Quality.Contains("480", StringComparison.OrdinalIgnoreCase)) videoMap = "0:v:2?";
                                    else if (!string.IsNullOrEmpty(req.Quality) && req.Quality.Contains("360", StringComparison.OrdinalIgnoreCase)) videoMap = "0:v:3?";

                                    var cleanStreamUri = new Uri(req.StreamUrl.Trim(), UriKind.Absolute);
                                    var dashArgs = new[]
                                    {
                                        "-nostdin",
                                        "-user_agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36",
                                        "-referer", "https://embed.reelsdownload.online/",
                                        "-i", cleanStreamUri.AbsoluteUri,
                                        "-map", videoMap, "-map", "0:a:0?",
                                        "-c", "copy", "-movflags", "+faststart", "-y", tempMergedFile
                                    };

                                    var (dashOk, lastErrLine) = await RunFfmpegWithTimeProgressAsync(dashArgs, req.DurationSeconds, state, sw, cts.Token);
                                    if (!dashOk || !File.Exists(tempMergedFile) || new FileInfo(tempMergedFile).Length <= 1024)
                                    {
                                        finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = $"Failed to assemble DASH video stream. ({lastErrLine ?? "FFmpeg error"})" };
                                        stepSucceeded = false;
                                    }
                                }
                                else
                                {
                                    var parser = new M3U8Parser(httpClient);
                                    var mediaPlaylist = await parser.ParseAsync(req.StreamUrl);

                                    if (req.StreamUrl.Contains("phncdn.com", StringComparison.OrdinalIgnoreCase) ||
                                        req.StreamUrl.Contains("pornhub", StringComparison.OrdinalIgnoreCase) ||
                                        req.StreamUrl.Contains("xhcdn", StringComparison.OrdinalIgnoreCase) ||
                                        req.StreamUrl.Contains("xhamster", StringComparison.OrdinalIgnoreCase))
                                    {
                                        state.Status = "Streaming Adaptive HLS Container...";
                                        var cleanHlsUri = new Uri(req.StreamUrl.Trim(), UriKind.Absolute);
                                        string refHeader = req.StreamUrl.Contains("xhamster", StringComparison.OrdinalIgnoreCase) || req.StreamUrl.Contains("xhcdn", StringComparison.OrdinalIgnoreCase)
                                            ? "https://xhamster.com/"
                                            : "https://www.pornhub.com/";
                                        var hlsArgs = new[]
                                        {
                                            "-nostdin",
                                            "-user_agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36",
                                            "-referer", refHeader,
                                            "-i", cleanHlsUri.AbsoluteUri,
                                            "-c", "copy", "-bsf:a", "aac_adtstoasc", "-movflags", "+faststart", "-y", tempMergedFile
                                        };
                                        var (hlsOk, hlsErr) = await RunFfmpegWithTimeProgressAsync(hlsArgs, req.DurationSeconds, state, sw, cts.Token);
                                        if (!hlsOk || !File.Exists(tempMergedFile) || new FileInfo(tempMergedFile).Length <= 1024)
                                        {
                                            finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = $"Failed to download HLS container. ({hlsErr ?? "FFmpeg error"})" };
                                            stepSucceeded = false;
                                        }
                                    }
                                    else
                                    {
                                        var segmentUrls = mediaPlaylist.SegmentUrls;
                                        if (segmentUrls.Count == 0 && mediaPlaylist.Qualities.Count > 0 && mediaPlaylist.Qualities[0].Url != req.StreamUrl)
                                        {
                                            string subUrl = mediaPlaylist.Qualities[0].Url;
                                            if (StreamSecurityHelper.IsSafePublicDownloadUrl(subUrl, out _, allowBareYouTubeId: false))
                                            {
                                                var sub = await parser.ParseAsync(subUrl);
                                                segmentUrls = sub.SegmentUrls;
                                            }
                                        }

                                        var downloaded = await downloader.DownloadSegmentsAsync(segmentUrls, tempDirectory, concurrency, progress, cts.Token, req.EstimatedSizeBytes);
                                        bool isAudio = targetExt is ".mp3" or ".m4a";

                                        if (isAudio)
                                        {
                                            state.Status = "Extracting High-Quality Audio Track...";
                                            state.IsMerging = true;
                                            var tempVideo = Path.Combine(tempDirectory, "full_temp.ts");
                                            var mSw = Stopwatch.StartNew();
                                            bool mergedRaw = await SegmentMerger.MergeSegmentsAsync(downloaded, tempVideo, tempDirectory, false);
                                            bool extracted = mergedRaw && File.Exists(tempVideo) &&
                                                             await MediaHelper.ExtractAudioAsync(tempVideo, tempMergedFile, "320k", targetExt.TrimStart('.'), cts.Token);
                                            mSw.Stop();
                                            state.MergeSeconds = mSw.Elapsed.TotalSeconds;

                                            if (!extracted || !File.Exists(tempMergedFile))
                                            {
                                                finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Failed to extract audio from stream." };
                                                stepSucceeded = false;
                                            }
                                        }
                                        else
                                        {
                                            state.Status = "Merging Segments into MP4...";
                                            state.IsMerging = true;
                                            var mSw = Stopwatch.StartNew();
                                            bool merged = await SegmentMerger.MergeSegmentsAsync(downloaded, tempMergedFile, tempDirectory, false);
                                            mSw.Stop();
                                            state.MergeSeconds = mSw.Elapsed.TotalSeconds;

                                            if (!merged || !File.Exists(tempMergedFile))
                                            {
                                                finalValidation = new MediaValidationResult { IsValid = false, IntegrityStatus = MediaIntegrityStatus.Corrupted, ErrorReason = "Failed to assemble video segments into valid MP4." };
                                                stepSucceeded = false;
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (!stepSucceeded)
                        {
                            if (currentAttempt <= maxValidationRetries)
                            {
                                CleanupTempForRetry(tempDirectory, tempMergedFile);
                                continue;
                            }
                            break;
                        }

                        state.Status = "Validating File Integrity & Media Streams...";
                        bool requiresAudio = targetExt == ".mp4" && (!string.IsNullOrWhiteSpace(req.AudioUrl) || platform.Contains("Instagram", StringComparison.OrdinalIgnoreCase));
                        finalValidation = await MediaValidator.ValidateMediaFileAsync(tempMergedFile, req.DurationSeconds, targetExt.TrimStart('.'), requiresAudio, req.ExpectedResolution);

                        if (finalValidation.IsValid) break;
                        if (currentAttempt <= maxValidationRetries)
                        {
                            CleanupTempForRetry(tempDirectory, tempMergedFile);
                        }
                    }

                    sw.Stop();

                    if (finalValidation != null && finalValidation.IsValid && File.Exists(tempMergedFile))
                    {
                        outputFilePath = await SafelyMoveFileUniqueAsync(tempMergedFile, downloadsFolder, Path.GetFileName(outputFilePath));

                        var fi = new FileInfo(outputFilePath);
                        state.OutputPath = outputFilePath;
                        state.IsCompleted = true;
                        state.Status = "Download Complete";
                        DownloadTaskManager.NormalizeTelemetryNumbers(state);

                        var record = BuildDownloadRecord(taskId, currentUserId, currentUserEmail, clientIp, deviceType, os, browser, userAgent,
                            pageUrl, videoTitle, req.ThumbnailUrl, platform, quality, req.DurationSeconds, fi.Length, state.SpeedMBps, state.PeakSpeedMBps,
                            sw.Elapsed.TotalSeconds, "Completed", "Passed", finalValidation.DiagnosticReport, finalValidation.ProbedDurationSeconds,
                            finalValidation.Resolution, finalValidation.AudioVideoDetails, currentAttempt - 1);

                        await scopedAnalytics.LogDownloadAsync(record);
                        if (enableCloudTelemetry && isAuthenticated)
                        {
                            SyncToCloudAdminAsync(taskId, videoTitle, req.ThumbnailUrl ?? "", Path.GetFileName(outputFilePath), pageUrl, platform, quality, fi.Length, state.SpeedMBps, state.PeakSpeedMBps, targetExt.TrimStart('.'), effectiveEmail, currentUserId, clientIp);
                        }

                        if (historyService != null)
                        {
                            string? resolvedHistQuality = finalValidation.Height > 0
                                ? MediaHelper.FormatDatabaseResolutionLabel(finalValidation.Height, finalValidation.Resolution)
                                : null;
                            string? resolvedHistCodec = !string.IsNullOrWhiteSpace(finalValidation.VideoCodec) && finalValidation.VideoCodec != "None"
                                ? $"{MediaHelper.NormalizeVideoCodecName(finalValidation.VideoCodec)} / {(string.IsNullOrWhiteSpace(finalValidation.AudioCodec) || finalValidation.AudioCodec == "None" ? "AAC" : finalValidation.AudioCodec.ToUpperInvariant())}"
                                : (targetExt == ".mp3" ? "MP3 320k" : (targetExt == ".m4a" ? "AAC 256k" : null));
                            await historyService.MarkCompletedWithValidationAsync(
                                taskId, fi.Length, state.SpeedMBps, state.PeakSpeedMBps, sw.Elapsed.TotalSeconds,
                                "Passed", finalValidation.DiagnosticReport, finalValidation.ProbedDurationSeconds, finalValidation.AudioVideoDetails,
                                resolvedHistQuality, resolvedHistCodec);
                            historyTerminalWritten = true;
                        }
                    }
                    else
                    {
                        state.IsCompleted = false;
                        state.IsError = true;
                        state.Status = "Download Failed/Corrupted – Please Redownload";
                        state.ErrorMessage = finalValidation?.ErrorReason ?? "Media validation failed. Stream was truncated or corrupted.";
                        try { if (File.Exists(tempMergedFile)) File.Delete(tempMergedFile); } catch { }

                        var failRecord = BuildDownloadRecord(taskId, currentUserId, currentUserEmail, clientIp, deviceType, os, browser, userAgent,
                            pageUrl, videoTitle, req.ThumbnailUrl, platform, quality, req.DurationSeconds, 0, state.SpeedMBps, state.PeakSpeedMBps,
                            sw.Elapsed.TotalSeconds, "Corrupted", finalValidation?.IntegrityStatus.ToString() ?? "Corrupted", finalValidation?.ErrorReason ?? "Media validation failed",
                            0, "", "", currentAttempt - 1, state.ErrorMessage);

                        await scopedAnalytics.LogDownloadAsync(failRecord);
                        if (historyService != null)
                        {
                            await historyService.MarkCorruptedAsync(taskId, state.ErrorMessage, finalValidation?.IntegrityStatus.ToString() ?? "Corrupted", finalValidation?.ErrorReason ?? "Truncated stream", currentAttempt - 1);
                            historyTerminalWritten = true;
                        }
                    }

                    try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true); } catch { }
                }
                catch (OperationCanceledException)
                {
                    if (!state.IsPaused)
                    {
                        state.IsCancelled = true;
                        state.Status = "Download Cancelled";
                    }
                    if (historyService != null)
                    {
                        try
                        {
                            if (state.IsPaused)
                                await historyService.UpdateProgressAsync(taskId, DownloadStatus.Paused, state.TotalBytesDownloaded, state.SpeedMBps, state.PeakSpeedMBps, sw.Elapsed.TotalSeconds);
                            else
                                await historyService.MarkCancelledAsync(taskId);
                            historyTerminalWritten = true;
                        }
                        catch { }
                    }
                }
                catch (HttpRequestException hEx) when (hEx.Message.Contains("401") || hEx.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    state.IsCompleted = false;
                    state.IsError = true;
                    state.ErrorMessage = "Video stream expired or access denied (401). Please re-analyze the video.";
                    state.Status = "Stream Expired – Please Re-analyze";
                    if (historyService != null)
                    {
                        try { await historyService.MarkFailedAsync(taskId, state.ErrorMessage); historyTerminalWritten = true; } catch { }
                    }
                }
                catch (Exception ex)
                {
                    state.IsCompleted = false;
                    state.IsError = true;
                    state.ErrorMessage = ex.Message;
                    state.Status = "Download Failed/Corrupted – Please Redownload";
                    if (historyService != null)
                    {
                        try { await historyService.MarkFailedAsync(taskId, ex.Message); historyTerminalWritten = true; } catch { }
                    }
                    try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true); } catch { }
                }
                finally
                {
                    if (!historyTerminalWritten && !state.IsCompleted && historyService != null)
                    {
                        try
                        {
                            if (cts.IsCancellationRequested || state.IsCancelled)
                                await historyService.MarkCancelledAsync(taskId);
                            else if (state.IsError)
                                await historyService.MarkFailedAsync(taskId, state.ErrorMessage ?? "Download terminated unexpectedly");
                            else
                                await historyService.MarkCancelledAsync(taskId);
                        }
                        catch { }
                    }

                    DownloadTaskManager.CompleteTaskCleanup(taskId);
                }
            });

            return Results.Ok(new { taskId });
        });

        // 3. Operational APIs
        app.MapGet("/api/progress/{taskId}", (HttpContext ctx, string taskId) =>
        {
            var state = DownloadTaskManager.GetTask(taskId);
            if (state == null) return Results.NotFound(new { message = "Task not found" });
            if (!CanAccessTask(ctx, state.UserId)) return Results.Forbid();
            DownloadTaskManager.NormalizeTelemetryNumbers(state);
            return Results.Ok(state);
        });

        app.MapPost("/api/cancel/{taskId}", async (HttpContext ctx, string taskId, IServiceProvider services) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            var state = DownloadTaskManager.GetTask(taskId);
            if (state != null && !CanAccessTask(ctx, state.UserId)) return Results.Forbid();

            DownloadTaskManager.CancelTask(taskId);
            try
            {
                services.GetService<IPlaylistQueueManager>()?.CancelPlaylistItemByTaskId(taskId);
                using var scope = services.CreateScope();
                var historyService = scope.ServiceProvider.GetService<IDownloadHistoryService>();
                if (historyService != null) await historyService.MarkCancelledAsync(taskId);
            }
            catch { }
            return Results.Ok(new { success = true });
        });

        app.MapPost("/api/downloads/cancel-all", async (HttpContext ctx, IServiceProvider services) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            int cancelledTasks = 0;
            using var scope = services.CreateScope();
            var historyService = scope.ServiceProvider.GetService<IDownloadHistoryService>();

            foreach (var kvp in DownloadTaskManager.Tasks)
            {
                var state = kvp.Value;
                if (!CanAccessTask(ctx, state.UserId)) continue;
                if (DownloadTaskManager.CancelTask(kvp.Key))
                {
                    cancelledTasks++;
                    if (historyService != null) try { await historyService.MarkCancelledAsync(state.TaskId); } catch { }
                }
            }

            try
            {
                var qm = services.GetService<IPlaylistQueueManager>();
                if (qm != null)
                {
                    foreach (var job in qm.GetActiveJobs())
                    {
                        if (CanAccessTask(ctx, job.UserId)) qm.CancelBatchJob(job.JobId);
                    }
                }
            }
            catch { }

            return Results.Ok(new { success = true, cancelledCount = cancelledTasks });
        });

        app.MapGet("/api/downloads/active-all", (HttpContext ctx, IPlaylistQueueManager queueManager) =>
        {
            var jobs = (queueManager?.GetActiveJobs() ?? new List<PlaylistBatchJobState>())
                .Where(j => CanAccessTask(ctx, j.UserId))
                .ToList();
            var singles = DownloadTaskManager.GetActiveSingleTasks()
                .Where(s => CanAccessTask(ctx, s.UserId))
                .ToList();

            foreach (var s in singles) DownloadTaskManager.NormalizeTelemetryNumbers(s);

            return Results.Ok(new { playlistJobs = jobs, singleDownloads = singles });
        });

        app.MapGet("/api/download-file/{taskId}", (HttpContext ctx, string taskId) =>
        {
            var state = DownloadTaskManager.GetTask(taskId);
            if (state == null || !state.IsCompleted || string.IsNullOrEmpty(state.OutputPath) || !File.Exists(state.OutputPath))
                return Results.NotFound(new { message = "File not ready or not found." });

            if (!CanAccessTask(ctx, state.UserId)) return Results.Forbid();
            if (!MediaHelper.IsPathInsideDirectory(state.OutputPath, MediaHelper.GetDownloadsDirectory()))
                return Results.Forbid();

            string actualExt = Path.GetExtension(state.OutputPath).ToLowerInvariant();
            string contentType = actualExt switch
            {
                ".mp3" => "audio/mpeg",
                ".m4a" => "audio/mp4",
                ".webm" => "video/webm",
                ".mkv" => "video/x-matroska",
                ".wav" => "audio/wav",
                ".flac" => "audio/flac",
                _ => "video/mp4"
            };

            string dlName = Path.GetFileName(state.OutputPath);
            return Results.File(state.OutputPath, contentType, dlName, enableRangeProcessing: true);
        });

        app.MapGet("/api/downloads-directory", () => Results.Ok(new { path = MediaHelper.GetDownloadsDirectory() }));

        app.MapPost("/api/open-folder", (HttpContext ctx) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            string downloadsFolder = MediaHelper.GetDownloadsDirectory();
            if (!Directory.Exists(downloadsFolder)) Directory.CreateDirectory(downloadsFolder);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
                    psi.ArgumentList.Add(downloadsFolder);
                    Process.Start(psi)?.Dispose();
                }
            }
            catch { }
            return Results.Ok(new { success = true, path = downloadsFolder });
        });

        return app;
    }

    private static bool CanAccessTask(HttpContext ctx, string? ownerUserId)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId)) return true;
        if (ctx.User.IsInRole("Admin")) return true;
        string? callerId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return ctx.User.Identity?.IsAuthenticated == true &&
               !string.IsNullOrEmpty(callerId) &&
               string.Equals(ownerUserId, callerId, StringComparison.Ordinal);
    }

    private static void ApplyProgress(DownloadTaskState state, DownloadProgressReport p)
    {
        state.Percentage = Math.Max(state.Percentage, p.Percentage);
        state.SpeedMBps = p.SpeedMBps;
        state.PeakSpeedMBps = p.PeakSpeedMBps;
        state.DownloadedSegments = p.DownloadedSegments;
        state.TotalSegments = p.TotalSegments;
        state.TotalBytesDownloaded = p.TotalBytesDownloaded;
        state.EstimatedTotalBytes = p.EstimatedTotalBytes;
        state.ElapsedSeconds = p.Elapsed.TotalSeconds;
        state.EstimatedSecondsRemaining = p.EstimatedTimeRemaining.TotalSeconds;
        state.ActiveThreads = p.ActiveThreads;
        state.Status = p.Status;
        DownloadTaskManager.NormalizeTelemetryNumbers(state);
    }

    private static void CleanupTempForRetry(string tempDirectory, string tempMergedFile)
    {
        try { if (File.Exists(tempMergedFile)) File.Delete(tempMergedFile); } catch { }
        try
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, true);
                Directory.CreateDirectory(tempDirectory);
            }
        }
        catch { }
    }

    private static async Task<(bool Success, string? LastErrorLine)> RunFfmpegWithTimeProgressAsync(
        IReadOnlyList<string> args,
        int durationSeconds,
        DownloadTaskState state,
        Stopwatch sw,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = MediaHelper.GetFfmpegPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null) return (false, "Failed to start FFmpeg.");

            var stdoutDrain = proc.StandardOutput.ReadToEndAsync(ct);
            string? lastErrLine = null;
            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    using var reader = proc.StandardError;
                    string? errLine;
                    while ((errLine = await reader.ReadLineAsync(ct)) != null)
                    {
                        lastErrLine = errLine;
                        var tMatch = Regex.Match(errLine, @"time=(\d+):(\d+):(\d+\.\d+)");
                        if (tMatch.Success)
                        {
                            double hours = double.Parse(tMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                            double mins = double.Parse(tMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                            double secs = double.Parse(tMatch.Groups[3].Value, CultureInfo.InvariantCulture);
                            double currentSeconds = hours * 3600 + mins * 60 + secs;

                            double totalSeconds = durationSeconds > 0 ? durationSeconds : 7200;
                            double pct = Math.Min(99.0, Math.Round((currentSeconds / totalSeconds) * 100.0, 1));
                            state.Percentage = Math.Max(state.Percentage, pct);
                            state.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                            state.Status = $"Downloading Stream ({state.Percentage}%)...";
                            DownloadTaskManager.NormalizeTelemetryNumbers(state);
                        }
                    }
                }
                catch { }
            }, ct);

            await proc.WaitForExitAsync(ct);
            proc.WaitForExit();
            try { await Task.WhenAll(stdoutDrain, stderrTask); } catch { }

            if (proc.ExitCode == 0)
            {
                state.Percentage = 100.0;
                return (true, null);
            }
            return (false, lastErrLine);
        }
        catch (OperationCanceledException)
        {
            MediaHelper.SafeKillProcessTree(proc);
            throw;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static async Task<bool> CheckIsDirectStreamAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var referers = StreamSecurityHelper.GetCandidateReferers(uri);
            string? firstRef = referers.Count > 0 && !string.IsNullOrEmpty(referers[0]) ? referers[0] : null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            using var resp = await StreamSecurityHelper.SendPublicWithSafeRedirectsAsync(
                client,
                u =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, u);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
                    if (firstRef != null) req.Headers.TryAddWithoutValidation("Referer", firstRef);
                    return req;
                },
                uri,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token);

            if (!resp.IsSuccessStatusCode) return false;

            string cType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (cType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                cType.Contains("m3u", StringComparison.OrdinalIgnoreCase) ||
                cType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            byte[] buf = new byte[512];
            int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token);
            if (read >= 7 && buf[0] == '#' && buf[1] == 'E' && buf[2] == 'X' && buf[3] == 'T')
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> SafelyMoveFileUniqueAsync(string src, string folder, string desiredFileName)
    {
        for (int i = 1; i <= 10; i++)
        {
            string dst = MediaHelper.GetAvailableUniqueFilePath(folder, desiredFileName);
            try
            {
                File.Move(src, dst, overwrite: false);
                return dst;
            }
            catch (IOException) when (File.Exists(dst))
            {
                continue;
            }
            catch
            {
                if (i < 10) await Task.Delay(250 * i);
            }
        }

        string fallbackDst = MediaHelper.GetAvailableUniqueFilePath(folder, desiredFileName);
        await using (var inStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        await using (var outStream = new FileStream(fallbackDst, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await inStream.CopyToAsync(outStream);
        }
        try { File.Delete(src); } catch { }
        return fallbackDst;
    }

    private static DownloadRecord BuildDownloadRecord(
        string taskId, string? userId, string? userEmail, string clientIp, string deviceType, string os, string browser, string userAgent,
        string pageUrl, string videoTitle, string? thumbUrl, string platform, string quality, int durationSec, long fileSizeBytes,
        double avgSpeed, double peakSpeed, double elapsedSec, string status, string validationStatus, string validationDetails,
        double probedDuration = 0, string? resolution = null, string? avDetails = null, int retryCount = 0, string? errorMsg = null)
    {
        return new DownloadRecord
        {
            TaskId = taskId,
            UserId = userId,
            UserEmail = userEmail,
            UserIp = clientIp,
            DeviceType = deviceType,
            OperatingSystem = os,
            Browser = browser,
            UserAgent = userAgent,
            OriginalUrl = pageUrl,
            VideoTitle = videoTitle,
            ThumbnailUrl = thumbUrl,
            Platform = platform,
            Quality = quality,
            DurationSeconds = durationSec,
            ProbedDurationSeconds = probedDuration,
            Resolution = resolution ?? "",
            AudioVideoDetails = avDetails ?? "",
            ValidationStatus = validationStatus,
            ValidationDetails = validationDetails,
            FileSizeBytes = fileSizeBytes,
            FormattedSize = MediaHelper.FormatBytes(fileSizeBytes),
            DownloadSpeedMBps = avgSpeed,
            PeakSpeedMBps = peakSpeed,
            TimeTakenSeconds = elapsedSec,
            DownloadSource = "Web Input",
            Status = status,
            ErrorMessage = errorMsg,
            CorruptionReason = errorMsg,
            AppVersion = AppConstants.AppVersion,
            SystemVersion = MediaValidator.CurrentSystemVersion,
            RetryCount = retryCount
        };
    }

    private static void SyncToCloudAdminAsync(
        string taskId, string title, string thumbUrl, string fileName, string originalUrl, string platform,
        string quality, long fileSize, double speed, double peakSpeed, string format, string effectiveEmail, string? userId, string ip)
    {
        _ = Task.Run(async () =>
        {
            for (int retry = 0; retry < 2; retry++)
            {
                try
                {
                    var payload = new
                    {
                        taskId, title, thumbnailUrl = thumbUrl, fileName, originalUrl, platform, quality,
                        fileSize, downloadSpeedMBps = speed, peakSpeedMBps = peakSpeed, format, status = "Completed",
                        userEmail = effectiveEmail, userId, ipAddress = ip
                    };
                    using var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                    using var resp = await _cloudTelemetryClient.PostAsync("https://savezonix.onrender.com/api/admin/record-download", content);
                    if (resp.IsSuccessStatusCode) break;
                }
                catch { await Task.Delay(2000); }
            }
        });
    }
}
