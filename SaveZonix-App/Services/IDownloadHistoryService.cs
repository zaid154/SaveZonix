using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StreamHelper.Data;

namespace StreamHelper.Services;

public interface IDownloadHistoryService
{
    Task<DownloadHistory> CreateOrUpdateDownloadAsync(
        string taskId, string? userId, string? userEmail, string? userName,
        string originalUrl, string title, string fileName, string? thumbnailUrl,
        string platform, string mediaType, string format, string quality,
        string? codec, int durationSeconds, long estimatedBytes, int threads,
        string strategy);

    Task UpdateProgressAsync(string taskId, DownloadStatus status, long downloadedBytes, double avgSpeed, double peakSpeed, double elapsedSeconds);
    Task MarkCompletedAsync(string taskId, long finalSize, double avgSpeed, double peakSpeed, double totalSeconds);
    Task MarkCompletedWithValidationAsync(string taskId, long finalSize, double avgSpeed, double peakSpeed, double totalSeconds, string validationStatus, string validationDetails, double probedDuration, string audioVideoDetails, string? resolvedQuality = null, string? resolvedCodec = null);
    Task MarkCorruptedAsync(string taskId, string errorReason, string validationStatus, string validationDetails, int retryCount);
    Task MarkRetryingAsync(string taskId, int retryCount, string retryReason);
    Task MarkFailedAsync(string taskId, string errorReason);
    Task MarkCancelledAsync(string taskId);
    Task<int> ReconcileOrphanedDownloadsAsync(ISet<string>? activeTaskIds = null);
    Task<(List<DownloadHistory> Items, int TotalCount)> GetUserDownloadsAsync(string userId, int page, int pageSize, string? search, string? status, string? platform);
    Task<(List<DownloadHistory> Items, int TotalCount)> GetGuestDownloadsAsync(int page, int pageSize, string? search, string? status, string? platform);
    Task<(List<DownloadHistory> Items, int TotalCount)> GetAllDownloadsAsync(int page, int pageSize, string? search, string? status, string? platform, string? userEmail);
    Task<(int TotalCount, int CompletedCount, long TotalBytes)> GetUserAggregateStatsAsync(string userId);
    Task<DownloadHistory?> GetDownloadByIdAsync(string id);
    Task<bool> DeleteDownloadAsync(string id, string? userId = null);
    Task<bool> ClearAllDownloadsAsync(string? userId = null);
    Task<QualityUpgradeCacheEntry?> GetQualityUpgradeCacheAsync(string originalVideoId, TimeSpan? maxAge = null);
    Task SaveQualityUpgradeCacheAsync(string originalVideoId, string? upgradedVideoId, int upgradedMaxHeight);
    string SanitizeUrl(string url);
}
