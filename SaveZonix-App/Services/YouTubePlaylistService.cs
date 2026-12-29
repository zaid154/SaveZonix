using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using SaveZonix.Models;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos.Streams;
using Zonix.Core;

namespace SaveZonix.Services;

public class YouTubePlaylistService : IYouTubePlaylistService
{
    private readonly YoutubeClient _youtubeClient = Zonix.Core.YouTubeClientFactory.SharedClient;
    private readonly IMemoryCache _cache;
    private readonly object _cacheLock = new();

    public YouTubePlaylistService(IMemoryCache? memoryCache = null)
    {
        _cache = memoryCache ?? new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 1000
        });
    }

    private static string CacheKey(string playlistId) => $"ytpl:{playlistId}";
    private static string QueueKey(string key) => $"ytq:{key}";
    private static string ResolutionCacheKey(string videoId) => $"ytres:{videoId}";

    private void StorePlaylistCache(string playlistId, PlaylistInfoResult result)
    {
        _cache.Set(CacheKey(playlistId), result, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15)
        });
    }

    private bool TryGetPlaylistCache(string playlistId, out PlaylistInfoResult? cached) =>
        _cache.TryGetValue(CacheKey(playlistId), out cached);

    public string? ExtractPlaylistId(string urlOrId)
    {
        if (string.IsNullOrWhiteSpace(urlOrId)) return null;

        urlOrId = urlOrId.Trim();

        // 1. Direct Playlist ID pattern (usually starts with PL, UU, LL, FL, RD, OLAK5uy, etc.)
        if (Regex.IsMatch(urlOrId, @"^(?:PL|UU|LL|FL|RD|OLAK5uy)[a-zA-Z0-9_-]{10,}$", RegexOptions.IgnoreCase))
        {
            return urlOrId;
        }

        // 2. Query param ?list=... or &list=...
        var listMatch = Regex.Match(urlOrId, @"[?&]list=([a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase);
        if (listMatch.Success)
        {
            return listMatch.Groups[1].Value;
        }

        // 3. Fallback try YoutubeExplode PlaylistId.TryParse
        var parsed = PlaylistId.TryParse(urlOrId);
        if (parsed != null)
        {
            return parsed.Value.Value;
        }

        return null;
    }

    public string? ExtractVideoId(string urlOrId)
    {
        if (string.IsNullOrWhiteSpace(urlOrId)) return null;
        var match = Regex.Match(urlOrId, @"(?:v=|\/embed\/|\/v\/|youtu\.be\/|\/shorts\/)([a-zA-Z0-9_-]{11})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    public async Task<PlaylistInfoResult> LoadPlaylistAsync(string urlOrId, int? limit = null, int? offset = null, string? lastVideoId = null, CancellationToken cancellationToken = default)
    {
        string? playlistId = ExtractPlaylistId(urlOrId);
        string? seedVideoId = ExtractVideoId(urlOrId);

        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return new PlaylistInfoResult
            {
                Success = false,
                ErrorMessage = "Invalid YouTube Playlist URL or ID. Please check the URL and try again."
            };
        }

        bool isMix = playlistId.StartsWith("RD", StringComparison.OrdinalIgnoreCase) 
                     || urlOrId.Contains("start_radio=1", StringComparison.OrdinalIgnoreCase);

        // Determine target limit:
        // If limit is explicitly 0, load all.
        // If limit is specified > 0, use it.
        // If isMix and limit not specified, default to 25 (exact YouTube watch page queue).
        bool loadAll = (limit.HasValue && limit.Value == 0);
        int targetLimit = (limit.HasValue && limit.Value > 0) 
            ? limit.Value 
            : (loadAll ? (isMix ? 400 : 5000) : (isMix ? 25 : 100));

        int skipCount = (offset.HasValue && offset.Value > 0) ? offset.Value : 0;

        // Check 15-minute memory cache for instant response if cached has enough items
        if (!loadAll && TryGetPlaylistCache(playlistId, out var full) && full != null)
        {
            List<PlaylistVideoDto> snapshot;
            int totalKnown;
            bool fullHasMore;
            lock (_cacheLock)
            {
                snapshot = full.Videos?.ToList() ?? new List<PlaylistVideoDto>();
                totalKnown = full.TotalKnownVideos > 0 ? full.TotalKnownVideos : snapshot.Count;
                fullHasMore = full.HasMore;
            }

            long needed = (long)skipCount + targetLimit;
            if (snapshot.Count > 0 && (snapshot.Count >= needed || (!fullHasMore && snapshot.Count > skipCount)))
            {
                var pagedVideos = snapshot.Skip(skipCount).Take(targetLimit).ToList();
                if (pagedVideos.Count > 0)
                {
                    bool moreAvailable = (skipCount + pagedVideos.Count) < snapshot.Count || fullHasMore;
                    long sliceSec = pagedVideos.Sum(v => (long)v.DurationSeconds);
                    var sliceTs = TimeSpan.FromSeconds(sliceSec);
                    return new PlaylistInfoResult
                    {
                        Success = true,
                        Id = full.Id,
                        Title = full.Title,
                        Author = full.Author,
                        AuthorUrl = full.AuthorUrl,
                        ThumbnailUrl = full.ThumbnailUrl,
                        Description = full.Description,
                        VideoCount = pagedVideos.Count,
                        TotalKnownVideos = totalKnown,
                        HasMore = moreAvailable,
                        IsMix = isMix,
                        FormattedTotalDuration = sliceTs.TotalHours >= 1 ? $"{(int)sliceTs.TotalHours}h {sliceTs.Minutes}m" : $"{sliceTs.Minutes}m {sliceTs.Seconds}s",
                        Videos = pagedVideos
                    };
                }
            }
        }

        // Dynamic Seed-Chaining: When loading more items for a Mix and offset >= cached count
        if (isMix && !string.IsNullOrWhiteSpace(lastVideoId) && skipCount > 0)
        {
            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (TryGetPlaylistCache(playlistId, out var existingCache) && existingCache?.Videos != null)
            {
                lock (_cacheLock)
                {
                    foreach (var v in existingCache.Videos)
                        existingIds.Add(v.VideoId);
                }
            }

            try
            {
                var seedMixId = $"RD{lastVideoId}";
                var seedVideos = new List<PlaylistVideoDto>();

                await foreach (var video in _youtubeClient.Playlists.GetVideosAsync(seedMixId, cancellationToken))
                {
                    if (existingIds.Contains(video.Id.Value))
                        continue;

                    if (seedVideos.Count >= targetLimit)
                        break;

                    try
                    {
                        seedVideos.Add(CreateVideoDto(video, skipCount + seedVideos.Count + 1));
                    }
                    catch { }
                }

                if (seedVideos.Count > 0)
                {
                    string resTitle = "YouTube Mix";
                    string resAuthor = "YouTube";
                    int resTotalKnown = skipCount + seedVideos.Count;

                    lock (_cacheLock)
                    {
                        if (TryGetPlaylistCache(playlistId, out var prevCache) && prevCache != null)
                        {
                            var merged = new List<PlaylistVideoDto>(prevCache.Videos ?? new List<PlaylistVideoDto>());
                            merged.AddRange(seedVideos);
                            var updated = new PlaylistInfoResult
                            {
                                Success = prevCache.Success,
                                Id = prevCache.Id,
                                Title = prevCache.Title,
                                Author = prevCache.Author,
                                AuthorUrl = prevCache.AuthorUrl,
                                ThumbnailUrl = prevCache.ThumbnailUrl,
                                Description = prevCache.Description,
                                VideoCount = merged.Count,
                                TotalKnownVideos = merged.Count,
                                HasMore = seedVideos.Count >= targetLimit,
                                IsMix = prevCache.IsMix,
                                FormattedTotalDuration = prevCache.FormattedTotalDuration,
                                Videos = merged
                            };
                            StorePlaylistCache(playlistId, updated);
                            resTitle = updated.Title;
                            resAuthor = updated.Author;
                            resTotalKnown = merged.Count;
                        }
                    }

                    long totalSec = seedVideos.Sum(v => (long)v.DurationSeconds);
                    var ts = TimeSpan.FromSeconds(totalSec);

                    return new PlaylistInfoResult
                    {
                        Success = true,
                        Id = playlistId,
                        Title = resTitle,
                        Author = resAuthor,
                        ThumbnailUrl = seedVideos.FirstOrDefault()?.ThumbnailUrl ?? "",
                        VideoCount = seedVideos.Count,
                        TotalKnownVideos = resTotalKnown,
                        HasMore = seedVideos.Count > 0 && (skipCount + seedVideos.Count < 400),
                        IsMix = true,
                        FormattedTotalDuration = ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" : $"{ts.Minutes}m {ts.Seconds}s",
                        Videos = seedVideos
                    };
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[YouTube Mix Seed-Chain] Failed to chain from {lastVideoId}: {ex.Message}");
            }
        }

        try
        {
            var playlist = await _youtubeClient.Playlists.GetAsync(playlistId, cancellationToken);

            // Fetch seed video (the active playing video from v=...) if present
            PlaylistVideoDto? seedVideoDto = null;
            if (!string.IsNullOrWhiteSpace(seedVideoId))
            {
                try
                {
                    var seedVid = await _youtubeClient.Videos.GetAsync(seedVideoId, cancellationToken);
                    int seedSec = (int)(seedVid.Duration?.TotalSeconds ?? 0);
                    string seedDur = seedVid.Duration.HasValue
                        ? (seedVid.Duration.Value.TotalHours >= 1 
                            ? seedVid.Duration.Value.ToString(@"hh\:mm\:ss") 
                            : seedVid.Duration.Value.ToString(@"mm\:ss"))
                        : "00:00";

                    seedVideoDto = new PlaylistVideoDto
                    {
                        VideoId = seedVid.Id.Value,
                        Index = 1,
                        Title = seedVid.Title,
                        Author = seedVid.Author?.ChannelTitle ?? "YouTube Creator",
                        ChannelId = seedVid.Author?.ChannelId.Value ?? string.Empty,
                        DurationSeconds = seedSec,
                        FormattedDuration = seedDur,
                        ThumbnailUrl = seedVid.Thumbnails.GetWithHighestResolution()?.Url ?? $"https://i.ytimg.com/vi/{seedVid.Id}/hqdefault.jpg",
                        IsAvailable = true,
                        AvailableQualities = new List<string>(),
                        AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
                    };
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[YouTube Playlist] Could not probe seed video {seedVideoId}: {ex.Message}");
                }
            }

            // Preserve real playlist title instead of silently falling back to the first video's title
            string cleanTitle = SaveZonix.Core.MediaHelper.CleanDisplayTitle(playlist.Title);
            if (cleanTitle.StartsWith("Mix - ", StringComparison.OrdinalIgnoreCase) && isMix)
            {
                string mixSubject = SaveZonix.Core.MediaHelper.CleanDisplayTitle(cleanTitle.Substring("Mix - ".Length));
                cleanTitle = string.IsNullOrWhiteSpace(mixSubject) ? "YouTube Mix" : $"Mix - {mixSubject}";
            }

            var result = new PlaylistInfoResult
            {
                Success = true,
                Id = playlist.Id.Value,
                Title = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (isMix ? "YouTube Mix" : "YouTube Playlist"),
                Author = seedVideoDto?.Author ?? (playlist.Author?.ChannelTitle ?? "YouTube Creator"),
                AuthorUrl = playlist.Author?.ChannelUrl ?? "",
                ThumbnailUrl = seedVideoDto?.ThumbnailUrl ?? (playlist.Thumbnails.GetWithHighestResolution()?.Url ?? $"https://i.ytimg.com/vi/{playlistId}/hqdefault.jpg"),
                Description = playlist.Description,
                IsMix = isMix
            };

            var videos = new List<PlaylistVideoDto>();
            long totalSeconds = 0;
            bool hasMore = false;

            // If seed video exists, it MUST be Track #01 in the table
            if (seedVideoDto != null && skipCount == 0)
            {
                videos.Add(seedVideoDto);
                totalSeconds += seedVideoDto.DurationSeconds;
            }

            int streamIndex = (seedVideoDto != null && skipCount > 0) ? 1 : 0;
            await foreach (var video in _youtubeClient.Playlists.GetVideosAsync(playlist.Id, cancellationToken))
            {
                // Skip seed video duplicate when included as #01
                if (seedVideoDto != null && video.Id.Value == seedVideoDto.VideoId)
                {
                    continue;
                }

                streamIndex++;

                // Skip items before offset
                if (streamIndex <= skipCount)
                {
                    continue;
                }

                // Stop once targetLimit is reached
                if (videos.Count >= targetLimit)
                {
                    hasMore = true;
                    break;
                }

                int absoluteIndex = skipCount + videos.Count + 1;
                try
                {
                    var dto = CreateVideoDto(video, absoluteIndex);
                    totalSeconds += dto.DurationSeconds;
                    videos.Add(dto);
                }
                catch (Exception ex)
                {
                    videos.Add(new PlaylistVideoDto
                    {
                        VideoId = video.Id.Value,
                        Index = absoluteIndex,
                        Title = video.Title ?? "Unavailable Video",
                        Author = video.Author?.ChannelTitle ?? "Unknown",
                        DurationSeconds = 0,
                        FormattedDuration = "--:--",
                        ThumbnailUrl = "",
                        IsAvailable = false,
                        StatusReason = ex is VideoUnavailableException ? "Video is private, deleted or region-restricted" : ex.Message
                    });
                }
            }

            result.VideoCount = videos.Count;
            result.TotalKnownVideos = hasMore ? (isMix ? 400 : (skipCount + videos.Count + 50)) : (skipCount + videos.Count);
            result.HasMore = hasMore;
            result.Videos = videos;

            var ts = TimeSpan.FromSeconds(totalSeconds);
            result.FormattedTotalDuration = ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}h {ts.Minutes}m"
                : $"{ts.Minutes}m {ts.Seconds}s";

            lock (_cacheLock)
            {
                if (TryGetPlaylistCache(playlistId, out var cachedEntry) && cachedEntry != null)
                {
                    var mergedList = new List<PlaylistVideoDto>(cachedEntry.Videos ?? new List<PlaylistVideoDto>());
                    var existingSet = new HashSet<string>(mergedList.Select(v => v.VideoId), StringComparer.OrdinalIgnoreCase);
                    foreach (var v in videos)
                    {
                        if (existingSet.Add(v.VideoId))
                        {
                            mergedList.Add(v);
                        }
                    }
                    var updated = new PlaylistInfoResult
                    {
                        Success = cachedEntry.Success,
                        Id = cachedEntry.Id,
                        Title = cachedEntry.Title,
                        Author = cachedEntry.Author,
                        AuthorUrl = cachedEntry.AuthorUrl,
                        ThumbnailUrl = cachedEntry.ThumbnailUrl,
                        Description = cachedEntry.Description,
                        VideoCount = mergedList.Count,
                        TotalKnownVideos = hasMore ? (isMix ? 400 : (mergedList.Count + 50)) : mergedList.Count,
                        HasMore = hasMore,
                        IsMix = cachedEntry.IsMix,
                        FormattedTotalDuration = cachedEntry.FormattedTotalDuration,
                        Videos = mergedList
                    };
                    StorePlaylistCache(playlistId, updated);
                }
                else if (skipCount == 0)
                {
                    StorePlaylistCache(playlistId, result);
                }
            }

            return result;
        }
        catch (PlaylistUnavailableException)
        {
            return new PlaylistInfoResult
            {
                Success = false,
                ErrorMessage = "The specified YouTube playlist is private, deleted, or does not exist."
            };
        }
        catch (Exception ex)
        {
            return new PlaylistInfoResult
            {
                Success = false,
                ErrorMessage = $"Failed to load YouTube playlist: {ex.Message}"
            };
        }
    }

    public async Task<List<string>> GetAvailableResolutionsAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return new List<string> { "Auto", "Audio Only" };

        if (_cache.TryGetValue(ResolutionCacheKey(videoId), out List<string>? cached) && cached != null && cached.Count > 0)
        {
            return new List<string>(cached);
        }

        var resolutions = new List<string>();
        try
        {
            var manifest = await YouTubeClientFactory.GetManifestWithIosFallbackAsync(_youtubeClient, videoId, cancellationToken);
            var videoStreams = manifest.GetVideoStreams()
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .ThenByDescending(s => s.Bitrate)
                .Select(s => s.VideoQuality.Label)
                .Distinct()
                .ToList();

            if (videoStreams.Count > 0)
            {
                resolutions.AddRange(videoStreams);
            }

            resolutions.Add("Audio Only (HQ MP3 / M4A)");

            if (videoStreams.Count > 0)
            {
                _cache.Set(ResolutionCacheKey(videoId), new List<string>(resolutions), new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30)
                });
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[YouTube Playlist Service] Quality probe error for {videoId}: {ex.Message}");
            resolutions.AddRange(new[] { "Auto", "Audio Only" });
        }

        return resolutions;
    }

    public async Task<Dictionary<string, List<string>>> GetAvailableResolutionsBatchAsync(
        IEnumerable<string> videoIds,
        CancellationToken cancellationToken = default)
    {
        var distinctIds = videoIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(10)
            .ToList();

        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal);
        using var throttler = new SemaphoreSlim(6, 6);

        var tasks = distinctIds.Select(async id =>
        {
            await throttler.WaitAsync(cancellationToken);
            try
            {
                var res = await GetAvailableResolutionsAsync(id, cancellationToken);
                results[id] = res;
            }
            finally
            {
                throttler.Release();
            }
        });

        await Task.WhenAll(tasks);
        return new Dictionary<string, List<string>>(results, StringComparer.Ordinal);
    }

    public string SaveImportedQueue(ImportTabQueueRequest request)
    {
        var key = Guid.NewGuid().ToString("N");
        var videos = request.Items.Select((it, idx) => {
            var durationSec = 0;
            if (!string.IsNullOrWhiteSpace(it.Duration))
            {
                var parts = it.Duration.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s))
                {
                    durationSec = m * 60 + s;
                }
                else if (parts.Length == 3 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m2) && int.TryParse(parts[2], out var s2))
                {
                    durationSec = h * 3600 + m2 * 60 + s2;
                }
            }

            return new PlaylistVideoDto
            {
                Index = it.Index > 0 ? it.Index : idx + 1,
                VideoId = it.Id,
                Title = SaveZonix.Core.MediaHelper.CleanDisplayTitle(it.Title),
                Author = string.IsNullOrWhiteSpace(it.Author) ? "YouTube" : it.Author,
                DurationSeconds = durationSec,
                FormattedDuration = string.IsNullOrWhiteSpace(it.Duration) ? "00:00" : it.Duration,
                ThumbnailUrl = string.IsNullOrWhiteSpace(it.ThumbnailUrl) ? $"https://i.ytimg.com/vi/{it.Id}/hqdefault.jpg" : it.ThumbnailUrl,
                IsAvailable = true,
                AvailableQualities = new List<string>(),
                AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
            };
        }).ToList();

        var isMix = (request.Url ?? "").Contains("list=RD", StringComparison.OrdinalIgnoreCase) ||
                    (request.Url ?? "").Contains("start_radio=1", StringComparison.OrdinalIgnoreCase);

        string cleanTitle = SaveZonix.Core.MediaHelper.CleanDisplayTitle(request.Title);
        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            cleanTitle = isMix ? "YouTube Mix" : "YouTube Playlist";
        }

        var firstVid = videos.FirstOrDefault();
        var result = new PlaylistInfoResult
        {
            Success = true,
            Id = key,
            Title = cleanTitle,
            Author = firstVid?.Author ?? (request.Author ?? "YouTube Mix"),
            ThumbnailUrl = firstVid?.ThumbnailUrl ?? "",
            VideoCount = videos.Count,
            TotalKnownVideos = isMix ? 400 : (videos.Count >= 25 ? videos.Count + 50 : videos.Count),
            HasMore = isMix || videos.Count >= 25,
            IsMix = isMix,
            Videos = videos
        };

        _cache.Set(QueueKey(key), result, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
        });

        var playlistId = ExtractPlaylistId(request.Url ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            StorePlaylistCache(playlistId, result);
        }

        return key;
    }

    public PlaylistInfoResult? GetImportedQueue(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        if (_cache.TryGetValue(QueueKey(key), out PlaylistInfoResult? res) && res != null)
        {
            return res;
        }

        if (TryGetPlaylistCache(key, out var cached) && cached != null)
        {
            return cached;
        }

        return null;
    }

    private static string FormatDuration(TimeSpan? duration)
    {
        if (!duration.HasValue) return "00:00";
        return duration.Value.TotalHours >= 1
            ? duration.Value.ToString(@"hh\:mm\:ss")
            : duration.Value.ToString(@"mm\:ss");
    }

    private static PlaylistVideoDto CreateVideoDto(YoutubeExplode.Playlists.PlaylistVideo video, int index)
    {
        int durationSec = (int)(video.Duration?.TotalSeconds ?? 0);
        string thumb = video.Thumbnails.GetWithHighestResolution()?.Url ?? $"https://i.ytimg.com/vi/{video.Id}/hqdefault.jpg";

        return new PlaylistVideoDto
        {
            VideoId = video.Id.Value,
            Index = index,
            Title = video.Title ?? "Untitled Video",
            Author = video.Author?.ChannelTitle ?? "Unknown",
            ChannelId = video.Author?.ChannelId.Value ?? string.Empty,
            DurationSeconds = durationSec,
            FormattedDuration = FormatDuration(video.Duration),
            ThumbnailUrl = thumb,
            IsAvailable = true,
            AvailableQualities = new List<string>(),
            AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
        };
    }

    public async Task<PlaylistUpgradeResponse> UpgradeTracksToOfficial4KAsync(
        PlaylistUpgradeRequest request,
        StreamHelper.Services.IDownloadHistoryService? historyService = null,
        CancellationToken cancellationToken = default)
    {
        var tracks = (request?.Tracks ?? new List<PlaylistUpgradeTrackRequest>())
            .Where(t => !string.IsNullOrWhiteSpace(t?.VideoId))
            .GroupBy(t => t.VideoId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (tracks.Count == 0)
        {
            return new PlaylistUpgradeResponse { Success = true, ScannedCount = 0, UpgradedCount = 0 };
        }

        int? requestedTargetH = Zonix.Core.Extractors.YouTubeExtractor.ParseRequestedVideoHeight(request?.TargetQuality);
        int eligibilityCeilingH = requestedTargetH ?? 2160;

        // Constrain concurrent playlist upgrade lookups to at most 2 workers (alongside YouTubeExtractor's semaphore & jitter).
        using var scanGate = new SemaphoreSlim(2, 2);
        var tasks = tracks.Select(async track =>
        {
            string vid = track.VideoId.Trim();
            await scanGate.WaitAsync(cancellationToken);
            try
            {
                int origMaxH = track.OriginalMaxHeight;
                if (origMaxH <= 0)
                {
                    try
                    {
                        var origManifest = await YouTubeClientFactory.GetManifestWithIosFallbackAsync(_youtubeClient, vid, cancellationToken);
                        origMaxH = origManifest.GetVideoStreams()
                            .Select(s => s.VideoQuality.MaxHeight)
                            .DefaultIfEmpty(0)
                            .Max();
                    }
                    catch { }
                }

                if (origMaxH <= 0 || origMaxH >= eligibilityCeilingH)
                {
                    return new PlaylistUpgradeTrackResult
                    {
                        OriginalVideoId = vid,
                        WasUpgraded = false
                    };
                }

                string title = track.Title;
                string channelId = track.ChannelId;
                string channelTitle = track.ChannelTitle;
                TimeSpan? duration = track.DurationSeconds > 0 ? TimeSpan.FromSeconds(track.DurationSeconds) : null;

                if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(title) || !duration.HasValue)
                {
                    var origVideo = await _youtubeClient.Videos.GetAsync(vid, cancellationToken);
                    if (string.IsNullOrWhiteSpace(title)) title = origVideo.Title;
                    if (string.IsNullOrWhiteSpace(channelId)) channelId = origVideo.Author.ChannelId.Value;
                    if (string.IsNullOrWhiteSpace(channelTitle)) channelTitle = origVideo.Author.ChannelTitle;
                    duration ??= origVideo.Duration;
                }

                var upgrade = await Zonix.Core.Extractors.YouTubeExtractor.TryResolveOfficialUpgradeAsync(
                    _youtubeClient,
                    vid,
                    title,
                    channelId,
                    channelTitle,
                    duration,
                    origMaxH,
                    historyService,
                    cancellationToken,
                    targetMaxHeight: 4320);

                if (upgrade == null)
                {
                    return new PlaylistUpgradeTrackResult
                    {
                        OriginalVideoId = vid,
                        WasUpgraded = false
                    };
                }

                string tier = Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(upgrade.UpgradedMaxHeight);
                var resolutions = upgrade.UpgradedManifest.GetVideoStreams()
                    .OrderByDescending(s => s.VideoQuality.MaxHeight)
                    .ThenByDescending(s => s.Bitrate)
                    .Select(s => s.VideoQuality.Label)
                    .Distinct()
                    .ToList();
                resolutions.Add("Audio Only (HQ MP3 / M4A)");

                string thumb = upgrade.UpgradedVideo.Thumbnails.GetWithHighestResolution()?.Url
                    ?? $"https://i.ytimg.com/vi/{upgrade.UpgradedVideo.Id}/hqdefault.jpg";

                return new PlaylistUpgradeTrackResult
                {
                    OriginalVideoId = vid,
                    UpgradedVideoId = upgrade.UpgradedVideo.Id.Value,
                    UpgradedMaxHeight = upgrade.UpgradedMaxHeight,
                    UpgradedQualityLabel = tier,
                    UpgradedBadgeText = $"Upgraded • Official {tier}",
                    UpgradedThumbnailUrl = thumb,
                    UpgradedResolutions = resolutions,
                    WasUpgraded = true,
                    WasCacheHit = upgrade.WasCacheHit
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Playlist 4K Upgrade Notice] Track {vid} skipped: {ex.Message}");
                return new PlaylistUpgradeTrackResult
                {
                    OriginalVideoId = vid,
                    WasUpgraded = false
                };
            }
            finally
            {
                scanGate.Release();
            }
        });

        var results = (await Task.WhenAll(tasks)).ToList();
        return new PlaylistUpgradeResponse
        {
            Success = true,
            ScannedCount = results.Count,
            UpgradedCount = results.Count(r => r.WasUpgraded),
            Results = results
        };
    }
}
