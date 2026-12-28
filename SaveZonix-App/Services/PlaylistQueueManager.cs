using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SaveZonix.Core;
using SaveZonix.Models;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos.Streams;
using Zonix.Core;

namespace SaveZonix.Services;

public class PlaylistQueueManager : IPlaylistQueueManager
{
    private static readonly HttpClient _sharedHttpClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        MaxConnectionsPerServer = 500,
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    {
        Timeout = TimeSpan.FromHours(1)
    };

    private readonly ConcurrentDictionary<string, PlaylistBatchJobState> _jobs = new();
    private readonly YoutubeClient _youtubeClient = Zonix.Core.YouTubeClientFactory.SharedClient;
    public static string GenerateUniquePlaylistCode()
    {
        string codeHex = Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        return $"PL-{DateTime.UtcNow:MMdd}-{codeHex}";
    }

    private static string FormatFriendlyError(string? rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError)) return "Unknown download error";
        string err = rawError.ToLowerInvariant();
        if (err.Contains("no such host") || err.Contains("name resolution") || err.Contains("dns"))
            return "DNS Timeout: Server could not reach YouTube CDN";
        if (err.Contains("connection refused") || err.Contains("timed out") || err.Contains("timeout"))
            return "Connection Timeout: YouTube stream server timed out";
        if (err.Contains("forcibly closed") || err.Contains("transport connection") || err.Contains("connection reset"))
            return "Connection Closed: YouTube CDN reset network stream";
        if (err.Contains("private") || err.Contains("unavailable") || err.Contains("removed"))
            return "Video Unavailable: Video is private, age-restricted, or removed";
        if (err.Contains("geo") || err.Contains("country") || err.Contains("blocked"))
            return "Region Blocked: Video is blocked in your location";
        if (err.Contains("mux") || err.Contains("ffmpeg"))
            return "Muxing Error: FFmpeg failed to merge audio and video tracks";
        return rawError.Length > 90 ? rawError[..87] + "..." : rawError;
    }
    private readonly IServiceScopeFactory _scopeFactory;

    public PlaylistQueueManager(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public PlaylistBatchJobState? GetJobState(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var state))
        {
            UpdateJobStats(state);
            return state;
        }
        return null;
    }

    public List<PlaylistBatchJobState> GetActiveJobs()
    {
        foreach (var job in _jobs.Values)
        {
            UpdateJobStats(job);
        }

        return _jobs.Values
            .Where(j => j.EndTime == null &&
                        (j.ActiveCount > 0 || j.QueuedCount > 0) &&
                        j.Status != "Completed" &&
                        j.Status != "Cancelled" &&
                        j.Status != "Completed with Errors" &&
                        j.Status != "Failed")
            .OrderByDescending(j => j.CreatedAt)
            .ToList();
    }

    private void PersistCancellationAsync(string taskId)
    {
        if (string.IsNullOrEmpty(taskId)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                if (historyService != null)
                {
                    await historyService.MarkCancelledAsync(taskId).ConfigureAwait(false);
                }
            }
            catch { }
        });
    }

    private static CancellationTokenSource ResetCts(CancellationTokenSource? oldCts)
    {
        try { oldCts?.Dispose(); } catch { }
        return new CancellationTokenSource();
    }

    private void PruneFinishedJobs()
    {
        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var kv in _jobs)
        {
            if (kv.Value.EndTime.HasValue && kv.Value.EndTime.Value < cutoff && _jobs.TryRemove(kv.Key, out var removed))
            {
                try { removed.Cts?.Dispose(); } catch { }
                foreach (var it in removed.Items)
                {
                    try { it.Cts?.Dispose(); } catch { }
                }
            }
        }
    }

    public bool CancelBatchJob(string jobId)
    {
        if (_jobs.TryGetValue(jobId, out var job))
        {
            job.IsUserCancelled = true;
            try { job.Cts?.Cancel(); } catch { }
            job.Status = "Cancelled";
            job.EndTime ??= DateTime.UtcNow;
            foreach (var item in job.Items)
            {
                if (item.Status != "Completed")
                {
                    item.IsUserCancelled = true;
                    try { item.Cts?.Cancel(); } catch { }
                    item.Status = "Cancelled";
                    item.ErrorMessage = "Download cancelled by user";
                    PersistCancellationAsync(item.TaskId);
                }
            }
            UpdateJobStats(job);
            return true;
        }
        return false;
    }

    public bool CancelPlaylistItem(string jobId, string videoId)
    {
        if (_jobs.TryGetValue(jobId, out var job))
        {
            var item = job.Items.FirstOrDefault(i => i.VideoId == videoId || i.TaskId == videoId);
            if (item != null && item.Status != "Completed")
            {
                item.IsUserCancelled = true;
                try { item.Cts?.Cancel(); } catch { }
                item.Status = "Cancelled";
                item.ErrorMessage = "Download cancelled by user";
                PersistCancellationAsync(item.TaskId);
                UpdateJobStats(job);
                return true;
            }
        }
        return false;
    }

    public bool CancelPlaylistItemByTaskId(string taskId)
    {
        foreach (var job in _jobs.Values)
        {
            var item = job.Items.FirstOrDefault(i => i.TaskId == taskId || i.VideoId == taskId);
            if (item != null && item.Status != "Completed")
            {
                item.IsUserCancelled = true;
                try { item.Cts?.Cancel(); } catch { }
                item.Status = "Cancelled";
                item.ErrorMessage = "Download cancelled by user";
                PersistCancellationAsync(item.TaskId);
                UpdateJobStats(job);
                return true;
            }
        }
        return false;
    }

    public async Task<bool> RetryPlaylistItemAsync(string jobId, string videoId, string? taskId = null)
    {
        // 1. Try to find the item in active in-memory batch jobs
        PlaylistBatchJobState? job = null;
        PlaylistItemDownloadState? item = null;

        if (!string.IsNullOrEmpty(jobId) && _jobs.TryGetValue(jobId, out var foundJob))
        {
            job = foundJob;
            item = job.Items.FirstOrDefault(i => (!string.IsNullOrEmpty(taskId) && i.TaskId == taskId) || (!string.IsNullOrEmpty(videoId) && i.VideoId == videoId));
        }

        if (item == null)
        {
            foreach (var activeJob in _jobs.Values)
            {
                var candidate = activeJob.Items.FirstOrDefault(i => (!string.IsNullOrEmpty(taskId) && i.TaskId == taskId) || (!string.IsNullOrEmpty(videoId) && i.VideoId == videoId));
                if (candidate != null)
                {
                    job = activeJob;
                    item = candidate;
                    break;
                }
            }
        }

        // If found in an active job:
        if (job != null && item != null)
        {
            if (job.Cts == null || job.Cts.IsCancellationRequested)
            {
                job.Cts = ResetCts(job.Cts);
            }
            job.IsUserCancelled = false;
            job.EndTime = null;
            item.Cts = ResetCts(item.Cts);
            item.IsUserCancelled = false;
            item.Status = "Pending";
            item.Percentage = 0;
            item.SpeedMBps = 0;
            item.PeakSpeedMBps = 0;
            item.BytesDownloaded = 0;
            item.ErrorMessage = null;
            item.RetryCount++;

            job.Status = "Downloading";
            UpdateJobStats(job);

            using (var scope = _scopeFactory.CreateScope())
            {
                var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                if (historyService != null)
                {
                    try { await historyService.MarkRetryingAsync(item.TaskId, item.RetryCount, "User retried download"); } catch { }
                }
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await DownloadSingleItemAsync(item, job, job.Cts?.Token ?? CancellationToken.None);
                }
                catch (Exception ex)
                {
                    item.Status = "Failed";
                    item.ErrorMessage = ex.Message;
                }
                finally
                {
                    UpdateJobStats(job);
                    job.Status = job.FailedCount > 0 ? (job.CompletedCount > 0 ? "Completed with Errors" : "Failed") : (job.ActiveCount > 0 ? "Downloading" : "Completed");
                }
            });

            return true;
        }

        // 2. Fallback: Lookup item from Database DownloadHistory by taskId or videoId
        using var dbScope = _scopeFactory.CreateScope();
        var dbHistory = dbScope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
        if (dbHistory == null) return false;

        StreamHelper.Data.DownloadHistory? record = null;
        if (!string.IsNullOrEmpty(taskId))
        {
            record = await dbHistory.GetDownloadByIdAsync(taskId);
        }

        if (record == null && !string.IsNullOrEmpty(videoId))
        {
            var (allDownloads, _) = await dbHistory.GetAllDownloadsAsync(1, 500, null, null, null, null);
            record = allDownloads.FirstOrDefault(d => (!string.IsNullOrEmpty(d.OriginalUrl) && d.OriginalUrl.Contains(videoId)) || d.Id == videoId);
        }

        if (record == null) return false;

        string retryCode = !string.IsNullOrEmpty(record.DownloadStrategy) && record.DownloadStrategy.Contains("PL-")
            ? record.DownloadStrategy.Split('•')[0].Replace("Playlist:", "").Trim()
            : GenerateUniquePlaylistCode();
        var singleBatch = CreateBatchJobFromHistories(new List<StreamHelper.Data.DownloadHistory> { record }, retryCode, "Playlist Video");
        var retryItemState = singleBatch.Items[0];
        _jobs[singleBatch.JobId] = singleBatch;

        try { await dbHistory.MarkRetryingAsync(record.Id, retryItemState.RetryCount, "User retried download"); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await DownloadSingleItemAsync(retryItemState, singleBatch, singleBatch.Cts?.Token ?? CancellationToken.None);
            }
            catch (Exception ex)
            {
                retryItemState.Status = "Failed";
                retryItemState.ErrorMessage = ex.Message;
            }
            finally
            {
                UpdateJobStats(singleBatch);
                singleBatch.Status = retryItemState.Status == "Completed" ? "Completed" : "Failed";
            }
        });

        return true;
    }

    public async Task<bool> RetryAllFailedAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
        {
            return false;
        }

        var failedItems = job.Items.Where(i => i.Status == "Failed" || i.Status == "Cancelled").ToList();
        if (failedItems.Count == 0) return false;

        if (job.Cts == null || job.Cts.IsCancellationRequested)
        {
            job.Cts = ResetCts(job.Cts);
        }

        job.IsUserCancelled = false;
        job.EndTime = null;

        foreach (var item in failedItems)
        {
            item.IsUserCancelled = false;
            item.Status = "Pending";
            item.Percentage = 0;
            item.SpeedMBps = 0;
            item.PeakSpeedMBps = 0;
            item.BytesDownloaded = 0;
            item.ErrorMessage = null;
            item.RetryCount++;
            item.Cts = ResetCts(item.Cts);
        }

        job.Status = "Downloading";
        UpdateJobStats(job);

        using (var scope = _scopeFactory.CreateScope())
        {
            var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
            if (historyService != null)
            {
                foreach (var item in failedItems)
                {
                    try { await historyService.MarkRetryingAsync(item.TaskId, item.RetryCount, "Playlist batch retry"); } catch { }
                }
            }
        }

        _ = Task.Run(async () =>
        {
            using var semaphore = new SemaphoreSlim(Math.Clamp(job.Items.Count > 2 ? 3 : 2, 1, 3));
            var jobToken = job.Cts?.Token ?? CancellationToken.None;
            var tasks = failedItems.Select(async (item, idx) =>
            {
                try
                {
                    await Task.Delay(idx * 250, jobToken);
                    await semaphore.WaitAsync(jobToken);
                    try
                    {
                        await DownloadSingleItemAsync(item, job, jobToken);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    item.Status = job.IsUserCancelled || item.IsUserCancelled ? "Cancelled" : "Failed";
                    item.ErrorMessage = item.Status == "Cancelled" ? "Download cancelled by user" : "Retry cancelled or timed out";
                }
                catch (Exception ex)
                {
                    item.Status = "Failed";
                    item.ErrorMessage = ex.Message;
                }
                finally
                {
                    UpdateJobStats(job);
                }
            });

            await Task.WhenAll(tasks);
            UpdateJobStats(job);
            job.EndTime = DateTime.UtcNow;
            job.Status = job.IsUserCancelled
                ? "Cancelled"
                : (job.FailedCount > 0 ? (job.CompletedCount > 0 ? "Completed with Errors" : "Failed") : "Completed");
        });

        return true;
    }

    public async Task<bool> RetryFailedByGroupAsync(string groupIdentifier, string? groupKey = null)
    {
        if (string.IsNullOrWhiteSpace(groupIdentifier) && string.IsNullOrWhiteSpace(groupKey)) return false;

        string searchTarget = !string.IsNullOrWhiteSpace(groupIdentifier) ? groupIdentifier : groupKey!;

        // 1. Direct JobId match
        if (_jobs.ContainsKey(searchTarget))
        {
            return await RetryAllFailedAsync(searchTarget);
        }
        if (!string.IsNullOrEmpty(groupKey) && _jobs.ContainsKey(groupKey))
        {
            return await RetryAllFailedAsync(groupKey);
        }

        // 2. Search in-memory active jobs by PlaylistCode or Title
        var matchingJob = _jobs.Values.FirstOrDefault(j =>
            string.Equals(j.JobId, searchTarget, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(j.PlaylistCode, searchTarget, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(j.PlaylistTitle, searchTarget, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(groupKey) && (
                string.Equals(j.JobId, groupKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(j.PlaylistCode, groupKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(j.PlaylistTitle, groupKey, StringComparison.OrdinalIgnoreCase))));

        if (matchingJob != null)
        {
            return await RetryAllFailedAsync(matchingJob.JobId);
        }

        // 3. Fallback: Query database DownloadHistories
        using var scope = _scopeFactory.CreateScope();
        var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
        if (historyService == null) return false;

        // Parse playlist code and potential date from groupKey or groupIdentifier (e.g. PL-01_Slug_20260924)
        string targetKey = !string.IsNullOrWhiteSpace(groupKey) ? groupKey : groupIdentifier;
        string playlistCode = "";
        string datePart = "";
        if (targetKey.StartsWith("PL-", StringComparison.OrdinalIgnoreCase))
        {
            var parts = targetKey.Split('_');
            playlistCode = parts[0].Trim(); // e.g. "PL-01"
            if (parts.Length >= 3 && parts.Last().Length == 8 && long.TryParse(parts.Last(), out _))
            {
                datePart = parts.Last();
            }
        }
        else if (targetKey.StartsWith("PL_", StringComparison.OrdinalIgnoreCase))
        {
            var parts = targetKey.Split('_');
            if (parts.Length >= 3 && parts.Last().Length == 8 && long.TryParse(parts.Last(), out _))
            {
                datePart = parts.Last();
            }
        }

        var allRes = await historyService.GetAllDownloadsAsync(1, 1000, null, null, null, null);
        var failedHistories = allRes.Items
            .Where(d => (d.Status == StreamHelper.Data.DownloadStatus.Failed || d.Status == StreamHelper.Data.DownloadStatus.Cancelled) &&
                        !string.IsNullOrEmpty(d.OriginalUrl))
            .Where(d =>
            {
                // Exact strategy match
                if (d.DownloadStrategy != null && d.DownloadStrategy.Contains(targetKey, StringComparison.OrdinalIgnoreCase)) return true;
                if (!string.IsNullOrEmpty(groupIdentifier) && d.DownloadStrategy != null && d.DownloadStrategy.Contains(groupIdentifier, StringComparison.OrdinalIgnoreCase)) return true;

                // Match by Playlist Code (e.g. PL-01) and optional date
                if (!string.IsNullOrEmpty(playlistCode) && d.DownloadStrategy != null && d.DownloadStrategy.Contains($"Playlist: {playlistCode}", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(datePart))
                    {
                        return d.CreatedAt.ToString("yyyyMMdd") == datePart;
                    }
                    return true;
                }

                // Match by title
                if (d.Title != null && d.Title.Contains(targetKey, StringComparison.OrdinalIgnoreCase)) return true;

                return false;
            })
            .ToList();

        // If specific matching found none, try matching by code alone if present
        if (failedHistories.Count == 0 && !string.IsNullOrEmpty(playlistCode))
        {
            failedHistories = allRes.Items
                .Where(d => (d.Status == StreamHelper.Data.DownloadStatus.Failed || d.Status == StreamHelper.Data.DownloadStatus.Cancelled) &&
                            !string.IsNullOrEmpty(d.OriginalUrl) &&
                            d.DownloadStrategy != null && d.DownloadStrategy.Contains(playlistCode, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (failedHistories.Count == 0) return false;

        string defaultCode = !string.IsNullOrEmpty(playlistCode) ? playlistCode : GenerateUniquePlaylistCode();
        string defaultTitle = failedHistories.First().DownloadStrategy?.Replace("Playlist:", "").Trim() ?? "Retry Playlist Items";
        var newJob = CreateBatchJobFromHistories(failedHistories, defaultCode, defaultTitle);
        _jobs[newJob.JobId] = newJob;

        // Mark items as retrying in database immediately
        foreach (var item in newJob.Items)
        {
            try { await historyService.MarkRetryingAsync(item.TaskId, item.RetryCount, "Playlist batch retry"); } catch { }
        }

        _ = Task.Run(async () =>
        {
            using var semaphore = new SemaphoreSlim(Math.Clamp(newJob.Items.Count > 2 ? 4 : 2, 1, 6));
            var tasks = newJob.Items.Select(async (item, idx) =>
            {
                await Task.Delay(idx * 250);
                await semaphore.WaitAsync();
                try
                {
                    await DownloadSingleItemAsync(item, newJob, newJob.Cts?.Token ?? CancellationToken.None);
                }
                catch (Exception ex)
                {
                    item.Status = "Failed";
                    item.ErrorMessage = ex.Message;
                }
                finally
                {
                    semaphore.Release();
                    UpdateJobStats(newJob);
                }
            });

            await Task.WhenAll(tasks);
            UpdateJobStats(newJob);
            newJob.Status = newJob.FailedCount > 0 ? (newJob.CompletedCount > 0 ? "Completed with Errors" : "Failed") : "Completed";
        });

        return true;
    }

    private PlaylistBatchJobState CreateBatchJobFromHistories(
        List<StreamHelper.Data.DownloadHistory> histories,
        string defaultCode,
        string defaultTitle)
    {
        string newJobId = "job_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..8];
        string resolvedCode = defaultCode;
        string title = MediaHelper.CleanDisplayTitle(defaultTitle);
        if (string.IsNullOrWhiteSpace(title)) title = "YouTube Playlist";

        var first = histories.First();
        if (!string.IsNullOrEmpty(first.DownloadStrategy) && first.DownloadStrategy.StartsWith("Playlist:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = first.DownloadStrategy.Substring("Playlist:".Length).Split('•');
            if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0])) resolvedCode = parts[0].Trim();
            if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
            {
                string parsedTitle = MediaHelper.CleanDisplayTitle(parts[1]);
                if (!string.IsNullOrWhiteSpace(parsedTitle)) title = parsedTitle;
            }
        }
        else if (title.Contains('•'))
        {
            var titleParts = title.Split('•');
            if (titleParts.Length > 1 && !string.IsNullOrWhiteSpace(titleParts[1]))
            {
                string parsedTitle = MediaHelper.CleanDisplayTitle(titleParts[1]);
                if (!string.IsNullOrWhiteSpace(parsedTitle)) title = parsedTitle;
            }
        }

        string baseDownloads = GetDownloadsDirectory();
        string safeFolderTitle = SanitizeFileName(title);
        string retryFolder = Path.Combine(baseDownloads, safeFolderTitle);
        string legacyBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string legacyFolder = Path.Combine(legacyBase, safeFolderTitle);
        if (!Directory.Exists(retryFolder) && Directory.Exists(legacyFolder))
            retryFolder = legacyFolder;
        else if (!Directory.Exists(retryFolder))
            try { Directory.CreateDirectory(retryFolder); } catch { }

        return new PlaylistBatchJobState
        {
            JobId = newJobId,
            PlaylistCode = resolvedCode,
            PlaylistTitle = title,
            UserId = first.UserId,
            UserEmail = first.UserEmail,
            UserName = first.UserName,
            TotalVideos = histories.Count,
            QueuedCount = histories.Count,
            Status = "Downloading",
            OutputFolder = retryFolder,
            AutoUpgradeOfficial4K = Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality(first.Quality),
            Cts = new CancellationTokenSource(),
            Items = histories.Select((h, idx) =>
            {
                string vid = "";
                try
                {
                    if (!string.IsNullOrEmpty(h.OriginalUrl))
                    {
                        var uri = new Uri(h.OriginalUrl);
                        vid = System.Web.HttpUtility.ParseQueryString(uri.Query)["v"] ?? "";
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(vid)) vid = h.Id;

                int parsedIndex = idx + 1;
                bool hasPrefix = false;
                if (!string.IsNullOrEmpty(h.FileName))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(h.FileName, @"^(\d{1,3})\s*-\s*");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int idxVal))
                    {
                        parsedIndex = idxVal;
                        hasPrefix = true;
                    }
                }
                if (!hasPrefix && !string.IsNullOrEmpty(h.ValidationDetails))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(h.ValidationDetails, @"#(\d{1,3})");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int idxVal))
                    {
                        parsedIndex = idxVal;
                        hasPrefix = true;
                    }
                }

                return new PlaylistItemDownloadState
                {
                    TaskId = h.Id,
                    VideoId = vid,
                    Index = parsedIndex,
                    SubId = $"{resolvedCode} #{parsedIndex:D2}",
                    Title = h.Title,
                    ThumbnailUrl = !string.IsNullOrEmpty(h.ThumbnailUrl) ? h.ThumbnailUrl : $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg",
                    Quality = h.Quality,
                    Format = h.Format,
                    NumberPrefix = hasPrefix,
                    Status = "Pending",
                    RetryCount = h.RetryCount + 1,
                    Cts = new CancellationTokenSource()
                };
            }).ToList()
        };
    }

    public async Task<PlaylistBatchJobState> StartBatchDownloadAsync(PlaylistBatchDownloadRequest request, string? userId = null, string? userEmail = null, string? userName = null, CancellationToken cancellationToken = default)
    {
        string jobId = "job_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..8];
        string playlistCode = GenerateUniquePlaylistCode();

        string baseDownloads = !string.IsNullOrWhiteSpace(request.OutputFolder) && Directory.Exists(request.OutputFolder)
            ? request.OutputFolder
            : GetDownloadsDirectory();

        string cleanPlaylistTitle = MediaHelper.CleanDisplayTitle(request.PlaylistTitle);
        if (string.IsNullOrWhiteSpace(cleanPlaylistTitle)) cleanPlaylistTitle = "YouTube Playlist";

        string safePlaylistTitle = SanitizeFileName(cleanPlaylistTitle);
        string playlistFolder = Path.Combine(baseDownloads, safePlaylistTitle);
        if (!Directory.Exists(playlistFolder))
        {
            Directory.CreateDirectory(playlistFolder);
        }

        var cts = new CancellationTokenSource();
        int concurrency = Math.Clamp(request.Concurrency > 0 ? request.Concurrency : 3, 1, 3);

        var items = new List<PlaylistItemDownloadState>();
        if (request.Videos != null && request.Videos.Count > 0)
        {
            foreach (var v in request.Videos)
            {
                string thumb = !string.IsNullOrWhiteSpace(v.ThumbnailUrl)
                    ? v.ThumbnailUrl
                    : (!string.IsNullOrWhiteSpace(v.VideoId) ? $"https://i.ytimg.com/vi/{v.VideoId}/hqdefault.jpg" : "");
                string cleanItemTitle = MediaHelper.CleanDisplayTitle(v.Title);

                items.Add(new PlaylistItemDownloadState
                {
                    TaskId = "pl_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..8],
                    VideoId = v.VideoId,
                    Index = v.Index,
                    SubId = $"{playlistCode} #{v.Index:D2}",
                    Title = cleanItemTitle,
                    ThumbnailUrl = thumb,
                    FormattedDuration = v.FormattedDuration,
                    Quality = request.Quality,
                    Format = request.Format,
                    NumberPrefix = request.NumberPrefix,
                    Status = "Pending",
                    Cts = new CancellationTokenSource()
                });
            }
        }
        else
        {
            int index = 1;
            foreach (var vid in request.VideoIds)
            {
                items.Add(new PlaylistItemDownloadState
                {
                    TaskId = "pl_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N")[..8],
                    VideoId = vid,
                    Index = index,
                    SubId = $"{playlistCode} #{index++:D2}",
                    ThumbnailUrl = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg",
                    Quality = request.Quality,
                    Format = request.Format,
                    NumberPrefix = request.NumberPrefix,
                    Status = "Pending",
                    Cts = new CancellationTokenSource()
                });
            }
        }

        var subtitlePref = MediaHelper.ParseSubtitleSelection(request.SubtitleMode);
        string resolvedSubtitleMode = subtitlePref.Enabled ? request.SubtitleMode!.Trim() : "none";
        bool autoUpgradeEnabled = request.AutoUpgradeOfficial4K &&
            Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality(request.Quality);

        var job = new PlaylistBatchJobState
        {
            JobId = jobId,
            PlaylistCode = playlistCode,
            PlaylistTitle = cleanPlaylistTitle,
            PlaylistUrl = request.PlaylistUrl,
            UserId = userId,
            UserEmail = userEmail,
            UserName = userName,
            TotalVideos = items.Count,
            QueuedCount = items.Count,
            ActiveCount = 0,
            CompletedCount = 0,
            FailedCount = 0,
            Status = "Downloading",
            OutputFolder = playlistFolder,
            SubtitleMode = resolvedSubtitleMode,
            KeepExternalSubtitles = request.KeepExternalSubtitles,
            AutoUpgradeOfficial4K = autoUpgradeEnabled,
            Items = items,
            Cts = cts
        };

        PruneFinishedJobs();
        _jobs[jobId] = job;

        _ = Task.Run(async () =>
        {
            await ProcessBatchJobAsync(job, request, concurrency, cts.Token);
        });

        return job;
    }

    private async Task ProcessBatchJobAsync(PlaylistBatchJobState job, PlaylistBatchDownloadRequest request, int concurrency, CancellationToken cancellationToken)
    {
        using var semaphore = new SemaphoreSlim(concurrency);
        var tasks = new List<Task>();

        foreach (var item in job.Items)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (item.Status == "Pending")
                {
                    item.Status = job.IsUserCancelled ? "Cancelled" : "Failed";
                    item.ErrorMessage = job.IsUserCancelled ? "Download cancelled by user" : "Batch terminated before starting";
                }
                continue;
            }

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await semaphore.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    item.Status = (item.IsUserCancelled || job.IsUserCancelled) ? "Cancelled" : "Failed";
                    item.ErrorMessage = item.Status == "Cancelled" ? "Download cancelled by user" : "Download interrupted before start";
                    UpdateJobStats(job);
                    return;
                }

                try
                {
                    if (cancellationToken.IsCancellationRequested || item.Status == "Cancelled") return;
                    await DownloadSingleItemAsync(item, job, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    if (item.IsUserCancelled || job.IsUserCancelled)
                    {
                        item.Status = "Cancelled";
                        item.ErrorMessage = "Download cancelled by user";
                    }
                    else
                    {
                        item.Status = "Failed";
                        item.ErrorMessage = "Connection timed out or network stream interrupted";
                    }
                }
                catch (Exception ex)
                {
                    item.Status = "Failed";
                    item.ErrorMessage = ex.Message;
                }
                finally
                {
                    semaphore.Release();
                    UpdateJobStats(job);
                }
            }, CancellationToken.None));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch { }

        UpdateJobStats(job);
        job.EndTime = DateTime.UtcNow;
        job.Status = job.IsUserCancelled
            ? "Cancelled"
            : (job.FailedCount > 0 ? (job.CompletedCount > 0 ? "Completed with Errors" : "Failed") : "Completed");
    }

    private async Task DownloadSingleItemAsync(PlaylistItemDownloadState item, PlaylistBatchJobState job, CancellationToken batchToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(batchToken, item.Cts?.Token ?? CancellationToken.None);
        var ct = linkedCts.Token;
        string targetFolder = job.OutputFolder;

        item.StartTime = DateTime.UtcNow;
        if (job.StartTime == null) job.StartTime = DateTime.UtcNow;
        item.Status = "Analyzing...";
        item.Percentage = 5;

        var sw = Stopwatch.StartNew();
        string tempDirectory = Path.Combine(Path.GetTempPath(), "SaveZonix_PL_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDirectory);

            // Only query YouTube API for metadata if title or details are missing
            if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.ThumbnailUrl) || item.DurationSeconds <= 0)
            {
                if (item.DurationSeconds <= 0 && !string.IsNullOrWhiteSpace(item.FormattedDuration) && item.FormattedDuration != "00:00")
                {
                    if (TimeSpan.TryParse(item.FormattedDuration, out var parsedSpan))
                    {
                        item.DurationSeconds = (int)parsedSpan.TotalSeconds;
                    }
                    else
                    {
                        var parts = item.FormattedDuration.Split(':');
                        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && int.TryParse(parts[1], out int s))
                            item.DurationSeconds = m * 60 + s;
                        else if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m2) && int.TryParse(parts[2], out int s2))
                            item.DurationSeconds = h * 3600 + m2 * 60 + s2;
                    }
                }

                if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.ThumbnailUrl) || item.DurationSeconds <= 0)
                {
                    try
                    {
                        var video = await GetVideoMetadataWithRetryAsync(item.VideoId, ct);
                        if (string.IsNullOrWhiteSpace(item.Title)) item.Title = MediaHelper.CleanDisplayTitle(video.Title);
                        if (string.IsNullOrWhiteSpace(item.ThumbnailUrl)) item.ThumbnailUrl = video.Thumbnails.GetWithHighestResolution()?.Url ?? $"https://i.ytimg.com/vi/{video.Id}/hqdefault.jpg";
                        if (item.DurationSeconds <= 0) item.DurationSeconds = (int)(video.Duration?.TotalSeconds ?? 0);
                        if (string.IsNullOrWhiteSpace(item.FormattedDuration) || item.FormattedDuration == "00:00")
                        {
                            item.FormattedDuration = video.Duration.HasValue
                                ? (video.Duration.Value.TotalHours >= 1 ? video.Duration.Value.ToString(@"hh\:mm\:ss") : video.Duration.Value.ToString(@"mm\:ss"))
                                : "00:00";
                        }
                    }
                    catch
                    {
                        if (string.IsNullOrWhiteSpace(item.Title)) item.Title = $"Video {item.Index}";
                    }
                }
            }

            // Defensive Audio normalization
            if (item.Quality.Equals("AudioOnly", StringComparison.OrdinalIgnoreCase) &&
                !item.Format.Equals("MP3", StringComparison.OrdinalIgnoreCase) &&
                !item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase))
            {
                item.Format = "MP3";
            }

            string cleanItemDisplay = MediaHelper.CleanDisplayTitle(item.Title);
            if (!string.IsNullOrWhiteSpace(cleanItemDisplay)) item.Title = cleanItemDisplay;
            if (string.IsNullOrWhiteSpace(item.ThumbnailUrl) && !string.IsNullOrWhiteSpace(item.VideoId))
                item.ThumbnailUrl = $"https://i.ytimg.com/vi/{item.VideoId}/hqdefault.jpg";

            string safeTitle = SanitizeFileName(item.Title);
            string ext = item.Format.ToLowerInvariant() switch
            {
                "mp3" => ".mp3",
                "m4a" => ".m4a",
                "webm" => ".webm",
                _ => ".mp4"
            };

            // Only prefix index (01 - , 02 - ) if explicitly enabled by user
            string prefix = (item.NumberPrefix && item.Index > 0) ? $"{item.Index:D2} - " : "";
            string outFileName = $"{prefix}{safeTitle}{ext}";
            item.OutputFileName = outFileName;

            bool isAudioOnly = item.Format.Equals("MP3", StringComparison.OrdinalIgnoreCase) ||
                               item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase) ||
                               item.Quality.Equals("AudioOnly", StringComparison.OrdinalIgnoreCase);

            // Log download start to database history
            using (var scope = _scopeFactory.CreateScope())
            {
                var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                if (historyService != null)
                {
                    try
                    {
                        string pageUrl = $"https://www.youtube.com/watch?v={item.VideoId}";
                        string groupStrategy = $"Playlist: {job.PlaylistCode} • {job.PlaylistTitle} • Total: {job.TotalVideos}";
                        await historyService.CreateOrUpdateDownloadAsync(
                            item.TaskId, job.UserId, job.UserEmail, job.UserName ?? "Guest",
                            pageUrl, item.Title, outFileName, item.ThumbnailUrl,
                            "YouTube", isAudioOnly ? "Audio" : "Video",
                            item.Format.ToUpperInvariant(), item.Quality,
                            isAudioOnly ? (item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase) ? "AAC 256k" : "MP3 320k") : "Probing...",
                            item.DurationSeconds, 0, 4, groupStrategy);
                    }
                    catch { }
                }
            }

            const int maxDownloadAttempts = 3;
            for (int downloadAttempt = 1; downloadAttempt <= maxDownloadAttempts; downloadAttempt++)
            {
                try
                {
                    var manifest = await GetStreamManifestWithRetryAsync(item.VideoId, ct);

                    string tempOutput = Path.Combine(tempDirectory, "out" + ext);

                    sw.Restart();
                    long lastBytes = 0;
                    double lastSeconds = 0;
                    object progressLock = new();

                    int resolvedVideoHeight = 0;
                    string resolvedAudioCodecLabel = item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase) ? "AAC" : "MP3";
                    var downloadedSubs = new List<MediaHelper.SubtitleTrackInput>();
                    bool wasUpgradedToOfficialHigherRes = false;
                    int originalManifestMaxHeight = 0;
                    string effectiveVideoId = item.VideoId;
                    if (isAudioOnly)
                    {
                        bool isM4a = item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase);
                        item.ResolvedQuality = isM4a ? "Audio M4A" : "Audio MP3";
                        item.ResolvedCodec = isM4a ? "AAC 256k" : "MP3 320k";
                        item.Status = "⚡ Turbo Downloading Audio Track...";
                        var audioStreams = manifest.GetAudioOnlyStreams().ToList();
                        IStreamInfo? audioStream = null;
                        if (item.Format.Equals("M4A", StringComparison.OrdinalIgnoreCase))
                        {
                            audioStream = audioStreams
                                .Where(s => s.Container == YoutubeExplode.Videos.Streams.Container.Mp4)
                                .OrderByDescending(s => s.Bitrate)
                                .FirstOrDefault();
                        }
                        audioStream ??= audioStreams.OrderByDescending(s => s.Bitrate).FirstOrDefault();
                        if (audioStream == null)
                        {
                            throw new Exception("No audio stream available for this video.");
                        }

                        item.TotalBytes = audioStream.Size.Bytes;
                        string tempAudioRaw = Path.Combine(tempDirectory, "audio_raw.bin");

                        var audioProgress = new Progress<long>(readBytes =>
                        {
                            lock (progressLock)
                            {
                                item.BytesDownloaded = readBytes;
                                if (audioStream.Size.Bytes > 0)
                                {
                                    double pct = Math.Min(88.0, Math.Round((double)readBytes / audioStream.Size.Bytes * 85.0, 1));
                                    if (!double.IsNaN(pct) && !double.IsInfinity(pct)) item.Percentage = pct;
                                }
                                double elapsed = sw.Elapsed.TotalSeconds;
                                double deltaSec = elapsed - lastSeconds;
                                if (deltaSec >= 0.4)
                                {
                                    double diffMb = (item.BytesDownloaded - lastBytes) / (1024.0 * 1024.0);
                                    double spd = diffMb / deltaSec;
                                    if (double.IsNaN(spd) || double.IsInfinity(spd) || spd < 0) spd = 0;
                                    else if (spd > 500) spd = 500;

                                    item.SpeedMBps = Math.Round(spd, 1);
                                    if (item.SpeedMBps > item.PeakSpeedMBps) item.PeakSpeedMBps = item.SpeedMBps;
                                    lastSeconds = elapsed;
                                    lastBytes = item.BytesDownloaded;
                                }
                            }
                        });

                        await DownloadStreamParallelAsync(audioStream, tempAudioRaw, audioProgress, ct, turboChunks: 8);

                        if (item.Format.Equals("MP3", StringComparison.OrdinalIgnoreCase))
                        {
                            item.Status = "Converting to Studio-Quality MP3 (320 kbps)...";
                            item.Percentage = 90;
                            bool converted = await ExtractAudioAsync(tempAudioRaw, tempOutput, "320k", "mp3");
                            if (!converted || !File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                            {
                                throw new InvalidOperationException("MP3 audio transcode failed (FFmpeg missing or conversion error).");
                            }
                        }
                        else
                        {
                            item.Status = "Finalizing High-Quality M4A (256 kbps AAC)...";
                            item.Percentage = 90;
                            bool converted = await ExtractAudioAsync(tempAudioRaw, tempOutput, "256k", "m4a");
                            if (!converted || !File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                            {
                                throw new InvalidOperationException("M4A audio transcode failed (FFmpeg missing or conversion error).");
                            }
                        }
                    }
                    else
                    {
                        bool preferWebM = item.Format.Equals("WebM", StringComparison.OrdinalIgnoreCase);
                        var preferredContainer = preferWebM ? Container.WebM : Container.Mp4;
                        var allVideoStreams = manifest.GetVideoStreams().ToList();

                        IVideoStreamInfo? SelectBestMatchingVideo(int? requestedHeight)
                        {
                            // Always prioritize 1) Resolution height descending and 2) Bitrate descending BEFORE preferred container
                            // so high-bitrate VP9 4K/8K (~17-25 Mbps) beats lower-bitrate AV1 (~7-12 Mbps).
                            if (requestedHeight.HasValue)
                            {
                                return allVideoStreams
                                    .Where(s => s.VideoQuality.MaxHeight == requestedHeight.Value)
                                    .OrderByDescending(s => s.Bitrate)
                                    .ThenByDescending(s => s.Container == preferredContainer ? 1 : 0)
                                    .FirstOrDefault()
                                    ?? allVideoStreams
                                        .Where(s => s.VideoQuality.MaxHeight <= requestedHeight.Value)
                                        .OrderByDescending(s => s.VideoQuality.MaxHeight)
                                        .ThenByDescending(s => s.Bitrate)
                                        .ThenByDescending(s => s.Container == preferredContainer ? 1 : 0)
                                        .FirstOrDefault();
                            }

                            return allVideoStreams
                                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                                .ThenByDescending(s => s.Bitrate)
                                .ThenByDescending(s => s.Container == preferredContainer ? 1 : 0)
                                .FirstOrDefault();
                        }

                        int? parsedTargetHeight = Zonix.Core.Extractors.YouTubeExtractor.ParseRequestedVideoHeight(item.Quality);
                        originalManifestMaxHeight = allVideoStreams
                            .Select(s => s.VideoQuality.MaxHeight)
                            .DefaultIfEmpty(0)
                            .Max();

                        int maxCeiling = parsedTargetHeight ?? 2160;
                        if (job.AutoUpgradeOfficial4K &&
                            originalManifestMaxHeight > 0 &&
                            originalManifestMaxHeight < maxCeiling)
                        {
                            item.Status = "🔍 Checking for Official 1080p / 4K / 8K Version...";
                            try
                            {
                                var origVideo = await GetVideoMetadataWithRetryAsync(item.VideoId, ct);
                                using var upgradeScope = _scopeFactory.CreateScope();
                                var upgradeHistorySvc = upgradeScope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                                var upgrade = await Zonix.Core.Extractors.YouTubeExtractor.TryResolveOfficialUpgradeAsync(
                                    _youtubeClient,
                                    origVideo,
                                    originalManifestMaxHeight,
                                    upgradeHistorySvc,
                                    ct,
                                    targetMaxHeight: parsedTargetHeight ?? 4320);

                                if (upgrade != null)
                                {
                                    manifest = upgrade.UpgradedManifest;
                                    allVideoStreams = manifest.GetVideoStreams().ToList();
                                    effectiveVideoId = upgrade.UpgradedVideo.Id.Value;
                                    wasUpgradedToOfficialHigherRes = true;
                                    string tierLabel = Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(upgrade.UpgradedMaxHeight);
                                    item.Status = $"✨ Upgraded to Official {tierLabel} • Preparing Streams...";
                                }
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested || batchToken.IsCancellationRequested || item.Cts?.IsCancellationRequested == true)
                            {
                                throw;
                            }
                            catch (Exception upgradeEx)
                            {
                                Console.WriteLine($"[Playlist Official Upgrade Notice] Skipped for {item.VideoId}: {upgradeEx.Message}");
                            }
                        }

                        IVideoStreamInfo? videoStream = SelectBestMatchingVideo(parsedTargetHeight)
                            ?? manifest.GetMuxedStreams().OrderByDescending(s => s.VideoQuality).ThenByDescending(s => s.Bitrate).FirstOrDefault();

                        if (videoStream == null)
                        {
                            throw new Exception("No suitable video stream found.");
                        }

                        resolvedVideoHeight = videoStream.VideoQuality.MaxHeight;
                        item.ResolvedQuality = MediaHelper.FormatShortResolutionBadge(resolvedVideoHeight, videoStream.VideoQuality.Label);
                        item.ResolvedCodec = MediaHelper.NormalizeVideoCodecName(videoStream.VideoCodec);
                        resolvedAudioCodecLabel = preferWebM ? "Opus" : "AAC";

                        var subPref = MediaHelper.ParseSubtitleSelection(job.SubtitleMode);
                        var subtitleDownloadTask = subPref.Enabled
                            ? Zonix.Core.Extractors.YouTubeExtractor.DownloadSubtitlesAsSrtAsync(
                                _youtubeClient,
                                effectiveVideoId,
                                job.SubtitleMode,
                                Path.Combine(tempDirectory, "subs"),
                                ct)
                            : Task.FromResult(new List<MediaHelper.SubtitleTrackInput>());

                        if (videoStream is MuxedStreamInfo muxed && (!preferWebM || muxed.Container == Container.WebM))
                        {
                            item.Status = $"Downloading {videoStream.VideoQuality.Label} Stream...";
                            item.TotalBytes = muxed.Size.Bytes;

                            var muxProgress = new Progress<long>(readBytes =>
                            {
                                lock (progressLock)
                                {
                                    long clamped = Math.Max(item.BytesDownloaded, readBytes);
                                    item.BytesDownloaded = clamped;
                                    if (muxed.Size.Bytes > 0)
                                    {
                                        double pct = Math.Min(95.0, Math.Round((double)clamped / muxed.Size.Bytes * 95.0, 1));
                                        if (!double.IsNaN(pct) && !double.IsInfinity(pct)) item.Percentage = pct;
                                    }
                                    double elapsed = sw.Elapsed.TotalSeconds;
                                    double deltaSec = elapsed - lastSeconds;
                                    if (deltaSec >= 0.4)
                                    {
                                        double diffMb = (clamped - lastBytes) / (1024.0 * 1024.0);
                                        double spd = diffMb / deltaSec;
                                        if (double.IsNaN(spd) || double.IsInfinity(spd) || spd < 0) spd = 0;
                                        else if (spd > 500) spd = 500;

                                        item.SpeedMBps = Math.Round(spd, 1);
                                        if (item.SpeedMBps > item.PeakSpeedMBps) item.PeakSpeedMBps = item.SpeedMBps;
                                        lastSeconds = elapsed;
                                        lastBytes = clamped;
                                    }
                                }
                            });

                            string tempMuxRaw = Path.Combine(tempDirectory, "muxed_raw" + ext);
                            await Task.WhenAll(
                                DownloadStreamParallelAsync(muxed, tempMuxRaw, muxProgress, ct, turboChunks: 16),
                                subtitleDownloadTask);
                            downloadedSubs = await subtitleDownloadTask;

                            if (downloadedSubs.Count > 0 && !preferWebM)
                            {
                                item.Status = $"Embedding {downloadedSubs.Count} Subtitle(s)...";
                                item.Percentage = 95;
                                if (!await MediaHelper.EmbedSubtitlesAsync(tempMuxRaw, downloadedSubs, tempOutput, ct) ||
                                    !File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                                {
                                    File.Move(tempMuxRaw, tempOutput, true);
                                }
                            }
                            else
                            {
                                File.Move(tempMuxRaw, tempOutput, true);
                            }
                        }
                        else
                        {
                            var allAudioStreams = manifest.GetAudioOnlyStreams().ToList();
                            // When MP4 output is requested, pair with highest-bitrate native AAC (.mp4) audio stream first;
                            // fall back to best Opus/WebM (transcoded to AAC 256k on remux) only if no native AAC exists.
                            var audioStream = (!preferWebM
                                    ? allAudioStreams.Where(s => s.Container == Container.Mp4).OrderByDescending(s => s.Bitrate).FirstOrDefault()
                                    : allAudioStreams.Where(s => s.Container == Container.WebM).OrderByDescending(s => s.Bitrate).FirstOrDefault())
                                ?? allAudioStreams.OrderByDescending(s => s.Bitrate).FirstOrDefault();
                            resolvedAudioCodecLabel = preferWebM
                                ? (audioStream?.Container == Container.WebM ? "Opus" : "AAC")
                                : (audioStream?.Container == Container.Mp4 ? "AAC" : "AAC (256k)");

                            string vExt = videoStream.Container == Container.WebM ? ".webm" : ".mp4";
                            string aExt = audioStream?.Container == Container.Mp4 ? ".mp4" : ".webm";
                            string tempVideoRaw = Path.Combine(tempDirectory, "video_track" + vExt);
                            string tempAudioRaw = Path.Combine(tempDirectory, "audio_track" + aExt);

                            long totalExpected = videoStream.Size.Bytes + (audioStream?.Size.Bytes ?? 0);
                            item.TotalBytes = totalExpected;

                            long videoRead = 0;
                            long audioRead = 0;

                            void UpdateCombinedProgress()
                            {
                                lock (progressLock)
                                {
                                    long current = Math.Max(item.BytesDownloaded, Volatile.Read(ref videoRead) + Volatile.Read(ref audioRead));
                                    item.BytesDownloaded = current;
                                    if (totalExpected > 0)
                                    {
                                        double pct = Math.Min(92.0, Math.Round((double)current / totalExpected * 90.0, 1));
                                        if (!double.IsNaN(pct) && !double.IsInfinity(pct)) item.Percentage = pct;
                                    }
                                    double elapsed = sw.Elapsed.TotalSeconds;
                                    double deltaSec = elapsed - lastSeconds;
                                    if (deltaSec >= 0.4)
                                    {
                                        double diffMb = (current - lastBytes) / (1024.0 * 1024.0);
                                        double spd = diffMb / deltaSec;
                                        if (double.IsNaN(spd) || double.IsInfinity(spd) || spd < 0) spd = 0;
                                        else if (spd > 500) spd = 500;

                                        item.SpeedMBps = Math.Round(spd, 1);
                                        if (item.SpeedMBps > item.PeakSpeedMBps) item.PeakSpeedMBps = item.SpeedMBps;
                                        lastSeconds = elapsed;
                                        lastBytes = current;
                                    }
                                }
                            }

                            var videoProgress = new Progress<long>(b =>
                            {
                                lock (progressLock) { videoRead = Math.Max(videoRead, b); }
                                UpdateCombinedProgress();
                            });

                            var audioProgress = new Progress<long>(b =>
                            {
                                lock (progressLock) { audioRead = Math.Max(audioRead, b); }
                                UpdateCombinedProgress();
                            });

                            item.Status = $"⚡ Turbo Downloading {videoStream.VideoQuality.Label} + Audio (Parallel Chunks)...";

                            var videoTask = DownloadStreamParallelAsync(videoStream, tempVideoRaw, videoProgress, ct, turboChunks: 16);
                            var audioTask = audioStream != null
                                ? DownloadStreamParallelAsync(audioStream, tempAudioRaw, audioProgress, ct, turboChunks: 8)
                                : Task.CompletedTask;

                            await Task.WhenAll(videoTask, audioTask, subtitleDownloadTask);
                            downloadedSubs = await subtitleDownloadTask;

                            if (audioStream != null && !(videoStream is MuxedStreamInfo))
                            {
                                item.Status = downloadedSubs.Count > 0
                                    ? $"⚡ Combining Video + Audio + {downloadedSubs.Count} Subtitle(s)..."
                                    : "⚡ Combining Video + Audio (Instant Stream Copy)...";
                                item.Percentage = 93;

                                bool muxSuccess = await MuxVideoAndAudioAsync(tempVideoRaw, tempAudioRaw, tempOutput, downloadedSubs, ct);
                                if (!muxSuccess || !File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                                {
                                    throw new InvalidOperationException("Muxing audio and video tracks failed.");
                                }
                            }
                            else if (downloadedSubs.Count > 0 && !preferWebM)
                            {
                                item.Status = $"Embedding {downloadedSubs.Count} Subtitle(s)...";
                                item.Percentage = 94;
                                if (!await MediaHelper.EmbedSubtitlesAsync(tempVideoRaw, downloadedSubs, tempOutput, ct) ||
                                    !File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                                {
                                    File.Move(tempVideoRaw, tempOutput, true);
                                }
                            }
                            else
                            {
                                File.Move(tempVideoRaw, tempOutput, true);
                            }
                        }
                    }

                    item.Status = "Validating File Integrity...";
                    item.Percentage = 98;

                    if (!File.Exists(tempOutput) || new FileInfo(tempOutput).Length < 1024)
                    {
                        throw new IOException("Generated output file is missing or corrupted (0 bytes).");
                    }

                    string finalDestination = GetAvailableUniqueFilePath(targetFolder, outFileName);
                    File.Move(tempOutput, finalDestination, true);

                    if (!isAudioOnly && downloadedSubs.Count > 0 && (job.KeepExternalSubtitles || item.Format.Equals("WebM", StringComparison.OrdinalIgnoreCase)))
                    {
                        MediaHelper.SaveExternalSubtitlesAlongsideVideo(finalDestination, downloadedSubs);
                    }

                    item.OutputPath = finalDestination;
                    item.Percentage = 100;
                    item.Status = "Completed";
                    item.SpeedMBps = 0;
                    item.EndTime = DateTime.UtcNow;

                    long finalSize = File.Exists(finalDestination) ? new FileInfo(finalDestination).Length : item.TotalBytes;
                    if (finalSize > 0)
                    {
                        item.BytesDownloaded = finalSize;
                        item.TotalBytes = finalSize;
                    }
                    double totalSeconds = sw.Elapsed.TotalSeconds;
                    double avgSpeed = totalSeconds > 0 ? Math.Round((finalSize / (1024.0 * 1024.0)) / totalSeconds, 2) : 0;
                    if (double.IsNaN(avgSpeed) || double.IsInfinity(avgSpeed) || avgSpeed < 0) avgSpeed = 0;
                    else if (avgSpeed > 500) avgSpeed = 500;
                    item.DurationSecondsTaken = Math.Round(totalSeconds, 1);
                    item.AverageSpeedMBps = avgSpeed;

                    MediaValidationResult? probedMedia = null;
                    try
                    {
                        probedMedia = await MediaValidator.ValidateMediaFileAsync(finalDestination, item.DurationSeconds, item.Format, requireAudio: false);
                        if (probedMedia.Height > 0 && !isAudioOnly)
                        {
                            resolvedVideoHeight = probedMedia.Height;
                            item.ResolvedQuality = MediaHelper.FormatShortResolutionBadge(probedMedia.Height, probedMedia.Resolution);
                        }
                        if (!string.IsNullOrWhiteSpace(probedMedia.VideoCodec) && probedMedia.VideoCodec != "None" && !isAudioOnly)
                        {
                            item.ResolvedCodec = MediaHelper.NormalizeVideoCodecName(probedMedia.VideoCodec);
                        }
                        if (!string.IsNullOrWhiteSpace(probedMedia.AudioCodec) && probedMedia.AudioCodec != "None")
                        {
                            resolvedAudioCodecLabel = probedMedia.AudioCodec.ToUpperInvariant();
                        }
                    }
                    catch { }

                    using (var scope = _scopeFactory.CreateScope())
                    {
                        var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                        if (historyService != null)
                        {
                            try
                            {
                                string resolvedDbQuality = !isAudioOnly && resolvedVideoHeight > 0
                                    ? MediaHelper.FormatDatabaseResolutionLabel(resolvedVideoHeight, item.ResolvedQuality)
                                    : (!string.IsNullOrWhiteSpace(item.ResolvedQuality) ? item.ResolvedQuality : (item.Quality ?? "Best"));
                                string resolvedDbCodec = !string.IsNullOrWhiteSpace(item.ResolvedCodec)
                                    ? (isAudioOnly ? item.ResolvedCodec : $"{item.ResolvedCodec} / {resolvedAudioCodecLabel}")
                                    : "H.264 / AAC";
                                string upgradedTierLabel = resolvedVideoHeight >= 4320 ? "8K (4320p)" : "4K (2160p)";
                                string avSummary = (!isAudioOnly && wasUpgradedToOfficialHigherRes)
                                    ? $"Upgraded to Official {upgradedTierLabel} • {resolvedDbCodec}"
                                    : (!string.IsNullOrWhiteSpace(resolvedDbQuality) && !string.IsNullOrWhiteSpace(resolvedDbCodec)
                                        ? $"{item.SubId} • {resolvedDbQuality} • {resolvedDbCodec} • {item.Format}"
                                        : $"{item.SubId} • {item.Quality} • {item.Format}");
                                string validDetails = (!isAudioOnly && wasUpgradedToOfficialHigherRes)
                                    ? $"{item.SubId} upgraded from {originalManifestMaxHeight}p ({item.VideoId}) to {effectiveVideoId} ({resolvedDbQuality}) and verified on disk"
                                    : $"{item.SubId} saved and verified on disk";
                                double probedDur = (probedMedia != null && probedMedia.ProbedDurationSeconds > 0)
                                    ? probedMedia.ProbedDurationSeconds
                                    : item.DurationSeconds;
                                await historyService.MarkCompletedWithValidationAsync(
                                    item.TaskId, finalSize, avgSpeed, item.PeakSpeedMBps > 0 ? item.PeakSpeedMBps : avgSpeed, totalSeconds,
                                    "Passed", validDetails, probedDur, avSummary,
                                    resolvedDbQuality, resolvedDbCodec);
                            }
                            catch { }
                        }
                    }

                    break; // Download succeeded!
                }
                catch (Exception ex) when (downloadAttempt < maxDownloadAttempts && !ct.IsCancellationRequested && !batchToken.IsCancellationRequested && item.Cts?.IsCancellationRequested != true)
                {
                    item.Status = $"Retrying after network blip ({downloadAttempt}/{maxDownloadAttempts})...";
                    Console.WriteLine($"[Playlist Download Retry] {item.SubId} ({item.VideoId}): attempt {downloadAttempt} failed ({ex.Message}). Retrying in {downloadAttempt * 2}s...");
                    await Task.Delay(TimeSpan.FromSeconds(downloadAttempt * 2), ct);
                    try
                    {
                        if (Directory.Exists(tempDirectory))
                        {
                            foreach (var f in Directory.GetFiles(tempDirectory))
                            {
                                try { File.Delete(f); } catch { }
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex.InnerException is OperationCanceledException || ct.IsCancellationRequested || batchToken.IsCancellationRequested || item.Cts?.IsCancellationRequested == true)
        {
            item.EndTime = DateTime.UtcNow;
            item.DurationSecondsTaken = Math.Round(sw.Elapsed.TotalSeconds, 1);
            bool wasUserCancelled = item.IsUserCancelled || job.IsUserCancelled;
            if (wasUserCancelled)
            {
                item.Status = "Cancelled";
                item.ErrorMessage = "Download cancelled by user";
                using (var scope = _scopeFactory.CreateScope())
                {
                    var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                    if (historyService != null)
                    {
                        try { await historyService.MarkCancelledAsync(item.TaskId); } catch { }
                    }
                }
            }
            else
            {
                string friendlyReason = "Connection timed out or network stream interrupted";
                if (ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) || ex is TimeoutException)
                    friendlyReason = "Network connection timed out";
                else if (ex.InnerException != null && !string.IsNullOrWhiteSpace(ex.InnerException.Message))
                    friendlyReason = FormatFriendlyError(ex.InnerException.Message);

                Console.WriteLine($"[Playlist Video Timeout/Abort] {item.SubId} ({item.VideoId}): {friendlyReason}");
                item.Status = "Failed";
                item.ErrorMessage = friendlyReason;
                using (var scope = _scopeFactory.CreateScope())
                {
                    var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                    if (historyService != null)
                    {
                        try { await historyService.MarkFailedAsync(item.TaskId, friendlyReason); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            item.EndTime = DateTime.UtcNow;
            item.DurationSecondsTaken = Math.Round(sw.Elapsed.TotalSeconds, 1);
            string friendlyReason = FormatFriendlyError(ex.Message);
            Console.WriteLine($"[Playlist Video Error] {item.SubId} ({item.VideoId}): {friendlyReason} (Raw: {ex.Message})");
            item.Status = "Failed";
            item.ErrorMessage = friendlyReason;
            using (var scope = _scopeFactory.CreateScope())
            {
                var historyService = scope.ServiceProvider.GetService<StreamHelper.Services.IDownloadHistoryService>();
                if (historyService != null)
                {
                    try { await historyService.MarkFailedAsync(item.TaskId, friendlyReason); } catch { }
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, true); } catch { }
        }
    }

    private void UpdateJobStats(PlaylistBatchJobState job)
    {
        lock (job)
        {
            var itemsSnapshot = job.Items.ToList();
            int total = itemsSnapshot.Count;
            int completed = itemsSnapshot.Count(i => i.Status == "Completed");
            int failed = itemsSnapshot.Count(i => i.Status == "Failed" || i.Status == "Cancelled");
            int queued = itemsSnapshot.Count(i => i.Status == "Pending");
            int active = itemsSnapshot.Count(i => i.Status != "Completed" && i.Status != "Failed" && i.Status != "Cancelled" && i.Status != "Pending");

            job.CompletedCount = completed;
            job.FailedCount = failed;
            job.ActiveCount = active;
            job.QueuedCount = queued;

            double overallPct = total > 0 ? Math.Round((double)completed / total * 100.0, 1) : 0;
            if (double.IsNaN(overallPct) || double.IsInfinity(overallPct) || overallPct < 0) overallPct = 0;
            job.OverallPercentage = overallPct;

            double sumInstantSpeed = itemsSnapshot
                .Where(i => i.SpeedMBps > 0 && !double.IsNaN(i.SpeedMBps) && !double.IsInfinity(i.SpeedMBps))
                .Sum(i => i.SpeedMBps);

            long nowTicks = Stopwatch.GetTimestamp();
            long currentTotalBytes = itemsSnapshot.Sum(i => i.BytesDownloaded);

            if (job.LastSampleTicks > 0)
            {
                double elapsedSec = (double)(nowTicks - job.LastSampleTicks) / Stopwatch.Frequency;
                if (elapsedSec >= 0.4)
                {
                    long deltaBytes = currentTotalBytes - job.LastSampleTotalBytes;
                    if (deltaBytes > 0)
                    {
                        double measuredSpeed = (deltaBytes / (1024.0 * 1024.0)) / elapsedSec;
                        if (double.IsNaN(measuredSpeed) || double.IsInfinity(measuredSpeed) || measuredSpeed < 0) measuredSpeed = 0;
                        else if (measuredSpeed > 500) measuredSpeed = 500;

                        if (measuredSpeed > 0.05)
                        {
                            job.SmoothedSpeedMBps = job.SmoothedSpeedMBps > 0
                                ? Math.Round(job.SmoothedSpeedMBps * 0.25 + measuredSpeed * 0.75, 1)
                                : Math.Round(measuredSpeed, 1);
                        }
                    }
                    else if (elapsedSec > 2.5 && sumInstantSpeed <= 0)
                    {
                        job.SmoothedSpeedMBps = Math.Max(0, Math.Round(job.SmoothedSpeedMBps * 0.6, 1));
                    }

                    if (double.IsNaN(job.SmoothedSpeedMBps) || double.IsInfinity(job.SmoothedSpeedMBps) || job.SmoothedSpeedMBps < 0)
                        job.SmoothedSpeedMBps = 0;
                    else if (job.SmoothedSpeedMBps > 500)
                        job.SmoothedSpeedMBps = 500;

                    job.LastSampleTicks = nowTicks;
                    job.LastSampleTotalBytes = currentTotalBytes;
                }
            }
            else
            {
                job.LastSampleTicks = nowTicks;
                job.LastSampleTotalBytes = currentTotalBytes;
            }

            double displaySpeed = sumInstantSpeed > 0 ? sumInstantSpeed : job.SmoothedSpeedMBps;
            if (active > 0 && displaySpeed <= 0 && job.SmoothedSpeedMBps > 0)
            {
                displaySpeed = job.SmoothedSpeedMBps;
            }

            if (double.IsNaN(displaySpeed) || double.IsInfinity(displaySpeed) || displaySpeed < 0) displaySpeed = 0;
            else if (displaySpeed > 500) displaySpeed = 500;

            job.OverallSpeedMBps = Math.Round(displaySpeed, 1);
            if (job.OverallSpeedMBps > job.PeakSpeedMBps) job.PeakSpeedMBps = job.OverallSpeedMBps;
            if (double.IsNaN(job.PeakSpeedMBps) || double.IsInfinity(job.PeakSpeedMBps) || job.PeakSpeedMBps < 0) job.PeakSpeedMBps = 0;
            else if (job.PeakSpeedMBps > 500) job.PeakSpeedMBps = 500;
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Self-Contained Helper Utilities
    // ─────────────────────────────────────────────────────────────
    private static string GetDownloadsDirectory() => MediaHelper.GetDownloadsDirectory();

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "video";
        name = System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"^\(\d+\)\s*", "");
        return MediaHelper.SanitizeFileName(name);
    }

    private static string GetAvailableUniqueFilePath(string folder, string fileName) =>
        MediaHelper.GetAvailableUniqueFilePath(folder, fileName);

    private async Task DownloadStreamToDiskAsync(IStreamInfo streamInfo, string targetPath, IProgress<long>? progress, CancellationToken ct)
    {
        using var stream = await _youtubeClient.Videos.Streams.GetAsync(streamInfo, ct);
        using var fileStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 524288, useAsync: true);

        byte[] buffer = new byte[524288]; // 512KB buffer for higher network throughput
        long totalRead = 0;
        int bytesRead;

        while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
            totalRead += bytesRead;
            progress?.Report(totalRead);
        }
        await fileStream.FlushAsync(ct);
    }

    // ─────────────────────────────────────────────────────────────
    // ⚡ TURBO BURST ENGINE (VidMate / yt-dlp Style for YouTube GoogleVideo)
    // 1. Splits streams into fast 4MB chunks (sweet spot for YouTube GoogleVideo burst without throttling)
    // 2. Uses a pool of 6 parallel worker tasks to pull chunks concurrently
    // 3. Writes directly into the target file via RandomAccess.WriteAsync at exact byte offsets
    //    (ZERO temporary .part files, ZERO file merge latency, ZERO disk clutter!)
    // 4. Emulates authentic YouTube HTML5 player HTTP headers to bypass play-rate pacing
    // ─────────────────────────────────────────────────────────────
    private static void AddYouTubePlayerHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
    }

    private async Task DownloadStreamParallelAsync(IStreamInfo streamInfo, string targetPath, IProgress<long>? progress, CancellationToken ct, int turboChunks = 32)
    {
        string directUrl = streamInfo.Url;
        long totalSize = streamInfo.Size.Bytes;

        if (string.IsNullOrEmpty(directUrl))
        {
            await DownloadStreamToDiskAsync(streamInfo, targetPath, progress, ct);
            return;
        }

        bool isYouTube = directUrl.Contains("googlevideo", StringComparison.OrdinalIgnoreCase) ||
                         directUrl.Contains("youtube", StringComparison.OrdinalIgnoreCase);

        // Verify HTTP Range support
        // YouTube GoogleVideo CDN ALWAYS supports byte ranges. If streamInfo.Size.Bytes > 0, we do not require a probe to succeed.
        bool supportsRange = isYouTube && totalSize > 0;
        if (!supportsRange)
        {
            try
            {
                using var probeReq = new HttpRequestMessage(HttpMethod.Get, directUrl);
                probeReq.Version = System.Net.HttpVersion.Version11;
                probeReq.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
                AddYouTubePlayerHeaders(probeReq);
                probeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

                using var probeResp = await _sharedHttpClient.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);
                supportsRange = probeResp.StatusCode == System.Net.HttpStatusCode.PartialContent;

                if (probeResp.Content.Headers.ContentRange?.Length.HasValue == true)
                {
                    totalSize = probeResp.Content.Headers.ContentRange.Length.Value;
                }
            }
            catch
            {
                if (isYouTube && totalSize > 0)
                {
                    supportsRange = true;
                }
            }
        }

        if (!supportsRange || totalSize <= 0)
        {
            await DownloadStreamToDiskAsync(streamInfo, targetPath, progress, ct);
            return;
        }

        // ─── TURBO MICRO-BURST CHUNK SIZING ──────────────
        // 512KB for audio (<6MB) yields 6-12 rapid slices that finish in 1-2 seconds
        // 1MB for medium files (6MB-30MB)
        // 2MB for large videos (30MB+)
        long chunkSize;
        if (totalSize <= 6L * 1024 * 1024)
        {
            chunkSize = 512L * 1024;
        }
        else if (totalSize <= 30L * 1024 * 1024)
        {
            chunkSize = 1024L * 1024;
        }
        else
        {
            chunkSize = 2L * 1024 * 1024;
        }

        var chunkRanges = new ConcurrentQueue<(int Index, long Start, long End)>();
        int chunkIdx = 0;
        for (long start = 0; start < totalSize; start += chunkSize)
        {
            long end = Math.Min(start + chunkSize - 1, totalSize - 1);
            chunkRanges.Enqueue((chunkIdx++, start, end));
        }

        try
        {
            if (File.Exists(targetPath)) File.Delete(targetPath);
            using (var targetFileHandle = File.OpenHandle(targetPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous, totalSize))
            {
                RandomAccess.SetLength(targetFileHandle, totalSize);

                int expectedChunkCount = chunkRanges.Count;
                int completedChunkCount = 0;
                long totalBytesDownloaded = 0;
                int workerCount = Math.Clamp(turboChunks, 2, Math.Min(24, Math.Max(2, expectedChunkCount)));
                var workers = new List<Task>(workerCount);

                for (int w = 0; w < workerCount; w++)
                {
                    workers.Add(Task.Run(async () =>
                    {
                        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(524288);
                        try
                        {
                            while (chunkRanges.TryDequeue(out var chunk) && !ct.IsCancellationRequested)
                            {
                                await DownloadSingleBurstChunkAsync(directUrl, totalSize, targetFileHandle, chunk.Start, chunk.End, buffer,
                                    bytesRead =>
                                    {
                                        long total = Interlocked.Add(ref totalBytesDownloaded, bytesRead);
                                        progress?.Report(total);
                                    }, ct);
                                Interlocked.Increment(ref completedChunkCount);
                            }
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }, ct));
                }

                await Task.WhenAll(workers);

                if (Volatile.Read(ref completedChunkCount) != expectedChunkCount ||
                    totalBytesDownloaded != totalSize)
                {
                    throw new IOException($"Parallel chunk download incomplete: {completedChunkCount}/{expectedChunkCount} chunks ({totalBytesDownloaded}/{totalSize} bytes).");
                }
            }

            if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != totalSize)
            {
                throw new IOException("Parallel chunk download produced truncated output file.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            throw;
        }
        catch (Exception chunkEx)
        {
            Console.WriteLine($"[Turbo Fallback] Parallel burst notice ({chunkEx.Message}). Using single-stream fallback...");
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            await DownloadStreamToDiskAsync(streamInfo, targetPath, progress, ct);
        }
    }

    private async Task DownloadSingleBurstChunkAsync(
        string url,
        long totalFileSize,
        Microsoft.Win32.SafeHandles.SafeFileHandle fileHandle,
        long rangeStart,
        long rangeEnd,
        byte[] buffer,
        Action<int> onBytesRead,
        CancellationToken ct,
        int maxRetries = 4)
    {
        int attempt = 0;
        long expectedLength = rangeEnd - rangeStart + 1;

        while (attempt < maxRetries && !ct.IsCancellationRequested)
        {
            attempt++;
            long writtenThisAttempt = 0;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(35));

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Version = System.Net.HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
                AddYouTubePlayerHeaders(request);
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(rangeStart, rangeEnd);

                using var response = await _sharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.EnsureSuccessStatusCode();

                bool singleFullChunkAllowed = rangeStart == 0 && expectedLength == totalFileSize;
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent && !singleFullChunkAllowed)
                {
                    throw new InvalidOperationException($"Server returned {(int)response.StatusCode} instead of 206 Partial Content.");
                }

                if (response.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                    response.Content.Headers.ContentRange is { HasRange: true } contentRange &&
                    contentRange.From.HasValue &&
                    contentRange.From.Value != rangeStart)
                {
                    throw new InvalidDataException($"Content-Range mismatch: expected {rangeStart}, got {contentRange.From.Value}.");
                }

                await using var contentStream = await response.Content.ReadAsStreamAsync(cts.Token);
                long currentFileOffset = rangeStart;
                int bytesRead;

                while (writtenThisAttempt < expectedLength)
                {
                    int toRead = (int)Math.Min(buffer.Length, expectedLength - writtenThisAttempt);
                    cts.CancelAfter(TimeSpan.FromSeconds(35));
                    bytesRead = await contentStream.ReadAsync(buffer.AsMemory(0, toRead), cts.Token);
                    if (bytesRead == 0) break;

                    await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, bytesRead), currentFileOffset, cts.Token);
                    currentFileOffset += bytesRead;
                    writtenThisAttempt += bytesRead;
                    onBytesRead(bytesRead);
                }

                if (writtenThisAttempt == expectedLength)
                {
                    return;
                }

                throw new IOException($"Burst chunk truncated ({writtenThisAttempt}/{expectedLength} bytes).");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (writtenThisAttempt > 0) onBytesRead((int)-writtenThisAttempt);
                throw;
            }
            catch (Exception) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                if (writtenThisAttempt > 0)
                {
                    onBytesRead((int)-writtenThisAttempt);
                }
                await Task.Delay(1000 * attempt, ct);
            }
        }

        throw new IOException($"Chunk {rangeStart}-{rangeEnd} failed after {maxRetries} attempts.");
    }

    private static string GetFfmpegPath() => MediaHelper.GetFfmpegPath();

    private static Task<bool> MuxVideoAndAudioAsync(
        string videoPath,
        string audioPath,
        string outputPath,
        IReadOnlyList<MediaHelper.SubtitleTrackInput>? subtitles = null,
        CancellationToken ct = default) =>
        MediaHelper.MuxVideoAndAudioAsync(videoPath, audioPath, outputPath, subtitles, ct);

    private static Task<bool> ExtractAudioAsync(string inputVideoPath, string outputAudioPath, string bitrate = "320k", string format = "mp3") =>
        MediaHelper.ExtractAudioAsync(inputVideoPath, outputAudioPath, bitrate, format);

    private async Task<YoutubeExplode.Videos.Video> GetVideoMetadataWithRetryAsync(string videoId, CancellationToken ct, int maxRetries = 4)
    {
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                return await _youtubeClient.Videos.GetAsync(videoId, ct);
            }
            catch (Exception ex) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                Console.WriteLine($"[Metadata DNS/Network Retry] Video {videoId} attempt {attempt} failed ({ex.Message}). Retrying in {attempt * 1.5}s...");
                await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }
        return await _youtubeClient.Videos.GetAsync(videoId, ct);
    }

    private async Task<YoutubeExplode.Videos.Streams.StreamManifest> GetStreamManifestWithRetryAsync(string videoId, CancellationToken ct, int maxRetries = 4)
    {
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                return await YouTubeClientFactory.GetManifestWithIosFallbackAsync(_youtubeClient, videoId, ct);
            }
            catch (Exception ex) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                Console.WriteLine($"[Manifest DNS/Network Retry] Video {videoId} attempt {attempt} failed ({ex.Message}). Retrying in {attempt * 1.5}s...");
                await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }
        return await YouTubeClientFactory.GetManifestWithIosFallbackAsync(_youtubeClient, videoId, ct);
    }
}
