using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using SaveZonix.Models;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos.Streams;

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
            SizeLimit = 250
        });
    }

    private static string CacheKey(string playlistId) => $"ytpl:{playlistId}";
    private static string QueueKey(string key) => $"ytq:{key}";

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
                        DurationSeconds = seedSec,
                        FormattedDuration = seedDur,
                        ThumbnailUrl = seedVid.Thumbnails.GetWithHighestResolution()?.Url ?? $"https://i.ytimg.com/vi/{seedVid.Id}/hqdefault.jpg",
                        IsAvailable = true,
                        AvailableQualities = new List<string> { "4K", "2K", "1080p", "720p", "480p", "MP3" },
                        AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
                    };
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[YouTube Playlist] Could not probe seed video {seedVideoId}: {ex.Message}");
                }
            }

            // Clean title: remove "Mix - " prefix if present so clean song title is displayed
            string cleanTitle = playlist.Title;
            if (cleanTitle.StartsWith("Mix - ", StringComparison.OrdinalIgnoreCase))
            {
                cleanTitle = cleanTitle.Substring("Mix - ".Length).Trim();
            }

            var result = new PlaylistInfoResult
            {
                Success = true,
                Id = playlist.Id.Value,
                Title = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (seedVideoDto?.Title ?? playlist.Title),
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
        var resolutions = new List<string>();
        try
        {
            var manifest = await _youtubeClient.Videos.Streams.GetManifestAsync(videoId, cancellationToken);
            var videoStreams = manifest.GetVideoStreams()
                .OrderByDescending(s => s.VideoQuality)
                .Select(s => s.VideoQuality.Label)
                .Distinct()
                .ToList();

            if (videoStreams.Count > 0)
            {
                resolutions.AddRange(videoStreams);
            }
            else
            {
                resolutions.AddRange(new[] { "4K", "2K", "1080p", "720p", "480p", "360p" });
            }

            resolutions.Add("Audio Only (HQ MP3 / M4A)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[YouTube Playlist Service] Quality probe error for {videoId}: {ex.Message}");
            resolutions.AddRange(new[] { "Best", "4K", "2K", "1080p", "720p", "480p", "360p", "Audio Only" });
        }

        return resolutions;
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
                Title = it.Title,
                Author = string.IsNullOrWhiteSpace(it.Author) ? "YouTube" : it.Author,
                DurationSeconds = durationSec,
                FormattedDuration = string.IsNullOrWhiteSpace(it.Duration) ? "00:00" : it.Duration,
                ThumbnailUrl = string.IsNullOrWhiteSpace(it.ThumbnailUrl) ? $"https://i.ytimg.com/vi/{it.Id}/hqdefault.jpg" : it.ThumbnailUrl,
                IsAvailable = true,
                AvailableQualities = new List<string> { "4K", "2K", "1080p", "720p", "480p", "MP3" },
                AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
            };
        }).ToList();

        string cleanTitle = (request.Title ?? "YouTube Mix (Active Tab)").Trim();
        if (cleanTitle.StartsWith("Mix - ", StringComparison.OrdinalIgnoreCase))
        {
            cleanTitle = cleanTitle.Substring("Mix - ".Length).Trim();
        }

        var isMix = (request.Url ?? "").Contains("list=RD", StringComparison.OrdinalIgnoreCase) ||
                    (request.Url ?? "").Contains("start_radio=1", StringComparison.OrdinalIgnoreCase);

        var firstVid = videos.FirstOrDefault();
        var result = new PlaylistInfoResult
        {
            Success = true,
            Id = key,
            Title = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (firstVid?.Title ?? "YouTube Mix"),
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
            DurationSeconds = durationSec,
            FormattedDuration = FormatDuration(video.Duration),
            ThumbnailUrl = thumb,
            IsAvailable = true,
            AvailableQualities = new List<string> { "4K", "2K", "1080p", "720p", "480p", "MP3" },
            AvailableFormats = new List<string> { "MP4", "WebM", "MP3", "M4A" }
        };
    }
}
