using System;
using System.Diagnostics;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;
using SaveZonix.Core;
using SaveZonix.Models;
using SaveZonix.Services;
using StreamHelper.Services;
using Zonix.Core;

namespace Zonix.Controllers;

public class PlaylistController : Controller
{
    private readonly IYouTubePlaylistService _playlistService;
    private readonly IPlaylistQueueManager _queueManager;
    private readonly IMongoCollection<BsonDocument>? _usersCollection;
    private readonly IDownloadHistoryService? _historyService;

    public PlaylistController(
        IYouTubePlaylistService playlistService,
        IPlaylistQueueManager queueManager,
        IMongoDatabase? mongoDb = null,
        IDownloadHistoryService? historyService = null)
    {
        _playlistService = playlistService;
        _queueManager = queueManager;
        _usersCollection = mongoDb?.GetCollection<BsonDocument>("users");
        _historyService = historyService;
    }

    [HttpGet("/playlist")]
    public IActionResult Index()
    {
        ViewData["Title"] = "YouTube Playlist Downloader — Studio Edition";
        ViewData["ActiveNav"] = "Playlist";
        return View();
    }

    [HttpPost("/api/playlist/load")]
    public async Task<IActionResult> LoadPlaylist([FromBody] PlaylistLoadRequest? req, CancellationToken ct)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (!string.IsNullOrWhiteSpace(req?.QueueKey))
        {
            var imported = _playlistService.GetImportedQueue(req.QueueKey);
            if (imported != null)
            {
                return Ok(imported);
            }
        }

        string? urlErr = null;
        if (string.IsNullOrWhiteSpace(req?.Url) || !IsSafePlaylistInput(req.Url, out urlErr))
        {
            return BadRequest(new { success = false, message = urlErr ?? "Playlist URL is required." });
        }

        var result = await _playlistService.LoadPlaylistAsync(req.Url, req.Limit, req.Offset, req.LastVideoId, ct);
        if (!result.Success)
        {
            return BadRequest(new { success = false, message = result.ErrorMessage ?? "Failed to load playlist." });
        }

        return Ok(result);
    }

    [HttpGet("/api/playlist/fetch")]
    public async Task<IActionResult> FetchPlaylist(
        [FromQuery] string url,
        [FromQuery] int? startIndex,
        [FromQuery] string? limit,
        [FromQuery] string? lastVideoId,
        CancellationToken ct)
    {
        string? urlErr = null;
        if (string.IsNullOrWhiteSpace(url) || !IsSafePlaylistInput(url, out urlErr))
        {
            return BadRequest(new { success = false, message = urlErr ?? "Playlist URL is required." });
        }

        int offset = (startIndex.HasValue && startIndex.Value > 1) ? startIndex.Value - 1 : 0;
        int parsedLimit = 25;
        if (string.Equals(limit, "all", StringComparison.OrdinalIgnoreCase))
        {
            parsedLimit = 0;
        }
        else if (int.TryParse(limit, out var numLimit))
        {
            parsedLimit = Math.Clamp(numLimit, 1, 500);
        }

        var result = await _playlistService.LoadPlaylistAsync(url, parsedLimit, offset, lastVideoId, ct);
        if (!result.Success)
        {
            return BadRequest(new { success = false, message = result.ErrorMessage ?? "Failed to fetch playlist items." });
        }

        return Ok(result);
    }

    [HttpPost("/api/playlist/fetch")]
    public async Task<IActionResult> FetchPlaylistPost(
        [FromBody] PlaylistLoadRequest? req,
        [FromQuery] int? startIndex,
        [FromQuery] string? limit,
        CancellationToken ct)
    {
        if (!IsTrustedOrigin()) return Forbid();

        string? targetUrl = req?.Url;
        string? urlErr = null;
        if (string.IsNullOrWhiteSpace(targetUrl) || !IsSafePlaylistInput(targetUrl, out urlErr))
        {
            return BadRequest(new { success = false, message = urlErr ?? "Playlist URL is required." });
        }

        int offset = (startIndex.HasValue && startIndex.Value > 1)
            ? startIndex.Value - 1
            : Math.Max(0, req?.Offset ?? 0);

        int parsedLimit = 25;
        if (string.Equals(limit, "all", StringComparison.OrdinalIgnoreCase))
        {
            parsedLimit = 0;
        }
        else if (int.TryParse(limit, out var numLimit))
        {
            parsedLimit = Math.Clamp(numLimit, 1, 500);
        }
        else if (req?.Limit.HasValue == true)
        {
            parsedLimit = req.Limit.Value == 0 ? 0 : Math.Clamp(req.Limit.Value, 1, 500);
        }

        var result = await _playlistService.LoadPlaylistAsync(targetUrl, parsedLimit, offset, req?.LastVideoId, ct);
        if (!result.Success)
        {
            return BadRequest(new { success = false, message = result.ErrorMessage ?? "Failed to fetch playlist items." });
        }

        return Ok(result);
    }

    [HttpPost("/api/playlist/import-tab-queue")]
    public IActionResult ImportTabQueue([FromBody] ImportTabQueueRequest? req)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (req?.Items == null || req.Items.Count == 0)
        {
            return BadRequest(new { success = false, message = "No items provided in tab queue." });
        }

        var queueKey = _playlistService.SaveImportedQueue(req);
        return Ok(new { success = true, queueKey, count = req.Items.Count });
    }

    [HttpGet("/api/playlist/get-imported-queue/{key}")]
    public IActionResult GetImportedQueue(string key)
    {
        var result = _playlistService.GetImportedQueue(key);
        if (result == null)
        {
            return NotFound(new { success = false, message = "Queue not found." });
        }
        return Ok(result);
    }

    [HttpPost("/api/playlist/probe")]
    public async Task<IActionResult> ProbeVideo([FromBody] PlaylistProbeRequest? req, CancellationToken ct)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (string.IsNullOrWhiteSpace(req?.VideoId))
        {
            return BadRequest(new { success = false, message = "Video ID is required." });
        }

        var resolutions = await _playlistService.GetAvailableResolutionsAsync(req.VideoId, ct);

        string formattedDuration = "";
        int durationSeconds = 0;
        if (req.IncludeDuration)
        {
            try
            {
                var ytClient = YouTubeClientFactory.SharedClient;
                var video = await ytClient.Videos.GetAsync(req.VideoId, ct);
                if (video.Duration.HasValue)
                {
                    durationSeconds = (int)video.Duration.Value.TotalSeconds;
                    formattedDuration = video.Duration.Value.TotalHours >= 1
                        ? video.Duration.Value.ToString(@"hh\:mm\:ss")
                        : video.Duration.Value.ToString(@"mm\:ss");
                }
            }
            catch { }
        }

        return Ok(new { success = true, videoId = req.VideoId, resolutions, formattedDuration, durationSeconds });
    }

    [HttpPost("/api/playlist/probe-batch")]
    public async Task<IActionResult> ProbeVideosBatch([FromBody] PlaylistBatchProbeRequest? req, CancellationToken ct)
    {
        if (!IsTrustedOrigin()) return Forbid();

        var ids = req?.VideoIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Take(10).ToList();
        if (ids == null || ids.Count == 0)
        {
            return BadRequest(new { success = false, message = "At least one Video ID is required." });
        }

        var results = await _playlistService.GetAvailableResolutionsBatchAsync(ids, ct);
        return Ok(new { success = true, results });
    }

    [HttpPost("/api/playlist/upgrade-4k")]
    public async Task<IActionResult> UpgradeTracksToOfficial4K([FromBody] PlaylistUpgradeRequest? req, CancellationToken ct)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (req?.Tracks == null || req.Tracks.Count == 0)
        {
            return BadRequest(new { success = false, message = "At least one track is required to scan for official higher-quality versions (1080p / 4K / 8K)." });
        }

        if (req.Tracks.Count > 50)
        {
            return BadRequest(new { success = false, message = "Scan batches are limited to 50 tracks per request." });
        }

        var response = await _playlistService.UpgradeTracksToOfficial4KAsync(req, _historyService, ct);
        return Ok(response);
    }

    [HttpPost("/api/playlist/download-batch")]
    [HttpPost("/api/playlist/start-batch")]
    public async Task<IActionResult> DownloadBatch([FromBody] PlaylistBatchDownloadRequest? req)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (req?.VideoIds == null || req.VideoIds.Count == 0)
        {
            return BadRequest(new { success = false, message = "Please select at least one video to download." });
        }

        string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        string? userEmail = User.FindFirstValue(ClaimTypes.Email);
        string userName = User.Identity?.Name ?? (!string.IsNullOrEmpty(userEmail) ? userEmail.Split('@')[0] : "Guest");

        if (!await HasActiveVipOrAdminAccessAsync())
        {
            return StatusCode(403, new
            {
                success = false,
                isVipRequired = true,
                message = "Batch Playlist Studio is an exclusive VIP PRO feature. Please upgrade to unlock unlimited 4K batch playlist downloads.",
                upgradeUrl = "https://savezonix-pro.vercel.app/#pricing"
            });
        }

        var job = await _queueManager.StartBatchDownloadAsync(req, userId, userEmail, userName, CancellationToken.None);
        return Ok(new
        {
            success = true,
            jobId = job.JobId,
            totalVideos = job.TotalVideos,
            message = $"Download queued for {job.TotalVideos} video(s)."
        });
    }

    [HttpGet("/api/playlist/active-jobs")]
    public IActionResult GetActiveJobs()
    {
        string? callerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        bool isAdmin = User.IsInRole("Admin");

        var jobs = _queueManager.GetActiveJobs()
            .Where(j => isAdmin || string.IsNullOrEmpty(j.UserId) || (!string.IsNullOrEmpty(callerId) && string.Equals(j.UserId, callerId, StringComparison.Ordinal)))
            .ToList();
        return Ok(jobs);
    }

    [HttpGet("/api/playlist/status/{jobId}")]
    public IActionResult GetStatus(string jobId)
    {
        var job = _queueManager.GetJobState(jobId);
        if (job == null)
        {
            return NotFound(new { success = false, message = "Job not found." });
        }
        if (!CanAccessJob(job.UserId)) return Forbid();

        return Ok(job);
    }

    [HttpPost("/api/playlist/cancel/{jobId}")]
    public IActionResult CancelBatch(string jobId)
    {
        if (!IsTrustedOrigin()) return Forbid();

        var job = _queueManager.GetJobState(jobId);
        if (job != null && !CanAccessJob(job.UserId)) return Forbid();

        bool cancelled = _queueManager.CancelBatchJob(jobId);
        return Ok(new { success = cancelled });
    }

    [HttpPost("/api/playlist/cancel-item")]
    public IActionResult CancelItem([FromBody] CancelPlaylistItemRequest? req)
    {
        if (!IsTrustedOrigin()) return Forbid();
        if (req == null || string.IsNullOrWhiteSpace(req.JobId) || string.IsNullOrWhiteSpace(req.VideoId))
            return BadRequest(new { success = false, message = "JobId and VideoId are required." });

        var job = _queueManager.GetJobState(req.JobId);
        if (job != null && !CanAccessJob(job.UserId)) return Forbid();

        bool cancelled = _queueManager.CancelPlaylistItem(req.JobId, req.VideoId);
        return Ok(new { success = cancelled });
    }

    [HttpPost("/api/playlist/retry-item")]
    public async Task<IActionResult> RetryItem([FromBody] RetryPlaylistItemRequest? req)
    {
        if (!IsTrustedOrigin()) return Forbid();
        if (req == null || string.IsNullOrWhiteSpace(req.JobId) || string.IsNullOrWhiteSpace(req.VideoId))
            return BadRequest(new { success = false, message = "JobId and VideoId are required." });

        if (!await HasActiveVipOrAdminAccessAsync())
        {
            return StatusCode(403, new { success = false, isVipRequired = true, message = "VIP subscription required for playlist batch retries." });
        }

        var job = _queueManager.GetJobState(req.JobId);
        if (job != null && !CanAccessJob(job.UserId)) return Forbid();

        bool retried = await _queueManager.RetryPlaylistItemAsync(req.JobId, req.VideoId, req.TaskId);
        return Ok(new { success = retried });
    }

    [HttpPost("/api/playlist/retry-all-failed/{jobId}")]
    public async Task<IActionResult> RetryAllFailed(string jobId, [FromQuery] string? groupKey = null)
    {
        if (!IsTrustedOrigin()) return Forbid();

        if (!await HasActiveVipOrAdminAccessAsync())
        {
            return StatusCode(403, new { success = false, isVipRequired = true, message = "VIP subscription required for playlist batch retries." });
        }

        var job = _queueManager.GetJobState(jobId);
        if (job != null && !CanAccessJob(job.UserId)) return Forbid();

        bool retried = await _queueManager.RetryFailedByGroupAsync(jobId, groupKey);
        return Ok(new { success = retried });
    }

    [HttpPost("/api/playlist/open-folder")]
    public IActionResult OpenFolder([FromBody] PlaylistBatchDownloadRequest? req)
    {
        if (!IsTrustedOrigin()) return Forbid();

        string downloadsRoot = MediaHelper.GetDownloadsDirectory();
        string folder = downloadsRoot;

        if (!string.IsNullOrWhiteSpace(req?.OutputFolder) &&
            MediaHelper.TryResolveConfinedSubfolder(req.OutputFolder, out string explicitDir) &&
            Directory.Exists(explicitDir))
        {
            folder = explicitDir;
        }
        else if (!string.IsNullOrWhiteSpace(req?.JobId))
        {
            var job = _queueManager.GetJobState(req.JobId);
            if (job != null &&
                !string.IsNullOrWhiteSpace(job.OutputFolder) &&
                MediaHelper.TryResolveConfinedSubfolder(job.OutputFolder, out string jobDir) &&
                Directory.Exists(jobDir))
            {
                folder = jobDir;
            }
        }
        else if (!string.IsNullOrWhiteSpace(req?.PlaylistTitle))
        {
            string rawTitle = req.PlaylistTitle.Trim();
            string cleanTitle = System.Text.RegularExpressions.Regex.Replace(rawTitle, @"^\(\d+\)\s*", "");
            string safeFolderName = MediaHelper.SanitizeFileName(cleanTitle);
            if (!string.IsNullOrEmpty(safeFolderName) && safeFolderName != "." && safeFolderName != "..")
            {
                string candidate = Path.GetFullPath(Path.Combine(downloadsRoot, safeFolderName));
                if (MediaHelper.IsPathInsideDirectory(candidate, downloadsRoot) && Directory.Exists(candidate))
                {
                    folder = candidate;
                }
            }
        }

        if (!Directory.Exists(folder))
        {
            try { Directory.CreateDirectory(folder); } catch { }
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
                psi.ArgumentList.Add(folder);
                Process.Start(psi)?.Dispose();
            }
            else if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                psi.ArgumentList.Add(folder);
                Process.Start(psi)?.Dispose();
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                psi.ArgumentList.Add(folder);
                Process.Start(psi)?.Dispose();
            }
        }
        catch { }

        return Ok(new { success = true, path = folder });
    }

    private bool IsTrustedOrigin() =>
        StreamSecurityHelper.IsTrustedLocalOrigin(Request.Headers.Origin, Request.Host.Value);

    private bool CanAccessJob(string? jobUserId)
    {
        if (string.IsNullOrWhiteSpace(jobUserId)) return true;
        if (User.IsInRole("Admin")) return true;
        string? callerId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return User.Identity?.IsAuthenticated == true &&
               !string.IsNullOrEmpty(callerId) &&
               string.Equals(jobUserId, callerId, StringComparison.Ordinal);
    }

    private static bool IsSafePlaylistInput(string url, out string? error)
    {
        error = null;
        string trimmed = url.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[a-zA-Z0-9_-]{10,64}$"))
            return true;

        return StreamSecurityHelper.IsSafePublicDownloadUrl(trimmed, out error, allowBareYouTubeId: true);
    }

    private async Task<bool> HasActiveVipOrAdminAccessAsync()
    {
        var configuredAdminKey = Environment.GetEnvironmentVariable("ADMIN_KEY");
        if (!string.IsNullOrWhiteSpace(configuredAdminKey) &&
            StreamSecurityHelper.ConstantTimeEquals(Request.Headers["x-admin-key"].FirstOrDefault(), configuredAdminKey))
        {
            return true;
        }

        if (User.Identity?.IsAuthenticated != true) return false;

        string? role = User.FindFirstValue(ClaimTypes.Role);
        if (User.IsInRole("Admin") || string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? userEmail = User.FindFirstValue(ClaimTypes.Email);
        if (!string.IsNullOrWhiteSpace(userEmail) && _usersCollection != null)
        {
            try
            {
                var norm = userEmail.Trim().ToLowerInvariant();
                var filter = Builders<BsonDocument>.Filter.Or(
                    Builders<BsonDocument>.Filter.Eq("email", norm),
                    Builders<BsonDocument>.Filter.Eq("Email", norm)
                );
                var userDoc = await _usersCollection.Find(filter).FirstOrDefaultAsync();
                if (userDoc != null)
                {
                    if (ReadBsonBool(userDoc, "isActive", "IsActive") == false) return false;

                    string docRole = ReadBsonString(userDoc, "role", "Role") ?? "User";
                    if (string.Equals(docRole, "Admin", StringComparison.OrdinalIgnoreCase)) return true;

                    bool hasVip = ReadBsonBool(userDoc, "isVip", "IsVip") == true;
                    if (hasVip)
                    {
                        DateTime? expiry = ReadBsonDateTime(userDoc, "vipExpiresAt", "VipExpiresAt");
                        return expiry == null || expiry >= DateTime.UtcNow;
                    }
                    return false;
                }
            }
            catch { }
        }

        return string.Equals(User.FindFirst("isVip")?.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadBsonString(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var val) && val != null && !val.IsBsonNull)
                return val.IsString ? val.AsString : val.ToString();
        }
        return null;
    }

    private static bool? ReadBsonBool(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var val) && val != null && !val.IsBsonNull && val.IsBoolean)
                return val.AsBoolean;
        }
        return null;
    }

    private static DateTime? ReadBsonDateTime(BsonDocument doc, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (doc.TryGetValue(k, out var val) && val != null && !val.IsBsonNull)
            {
                if (val.IsValidDateTime) return val.ToUniversalTime();
                if (val.IsString && DateTime.TryParse(val.AsString, out var dt)) return dt.ToUniversalTime();
            }
        }
        return null;
    }
}
