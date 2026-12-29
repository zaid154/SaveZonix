using SaveZonix.Models;

namespace SaveZonix.Services;

public interface IYouTubePlaylistService
{
    string? ExtractPlaylistId(string urlOrId);
    Task<PlaylistInfoResult> LoadPlaylistAsync(string urlOrId, int? limit = null, int? offset = null, string? lastVideoId = null, CancellationToken cancellationToken = default);
    Task<List<string>> GetAvailableResolutionsAsync(string videoId, CancellationToken cancellationToken = default);
    Task<Dictionary<string, List<string>>> GetAvailableResolutionsBatchAsync(IEnumerable<string> videoIds, CancellationToken cancellationToken = default);
    Task<PlaylistUpgradeResponse> UpgradeTracksToOfficial4KAsync(PlaylistUpgradeRequest request, StreamHelper.Services.IDownloadHistoryService? historyService = null, CancellationToken cancellationToken = default);
    string SaveImportedQueue(ImportTabQueueRequest request);
    PlaylistInfoResult? GetImportedQueue(string key);
}
