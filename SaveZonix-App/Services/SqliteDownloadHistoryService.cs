using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SaveZonix.Core;
using SaveZonix.Data;
using StreamHelper.Data;
using StreamHelper.Services;

namespace SaveZonix.Services;

public class SqliteDownloadHistoryService : IDownloadHistoryService
{
    private static readonly HashSet<string> SensitiveQueryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "sig", "signature", "key", "auth", "expire", "expires",
        "access_token", "refresh_token", "id_token", "secret", "session", "pass", "password"
    };

    private readonly IServiceProvider _serviceProvider;
    private static readonly Lock _initLock = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _initializedDbs = new(StringComparer.OrdinalIgnoreCase);

    public SqliteDownloadHistoryService(IServiceProvider serviceProvider, IConfiguration? config = null)
    {
        _serviceProvider = serviceProvider;
    }

    private static string GetDbCacheKey(SaveZonixDbContext db)
    {
        try
        {
            string? conn = db.Database.GetConnectionString();
            if (!string.IsNullOrWhiteSpace(conn)) return conn.Trim();
        }
        catch { }
        return "__default__";
    }

    public static async Task InitializeDatabaseAsync(IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
        string dbKey = GetDbCacheKey(db);
        if (_initializedDbs.ContainsKey(dbKey)) return;

        await db.Database.EnsureCreatedAsync();
        SaveZonixDbContext.ConfigureWalMode(db);
        EnsureLocalUsersTable(db);
        EnsureQualityUpgradeCacheTable(db);

        if (!await db.Downloads.AnyAsync())
        {
            await MigrateLegacyJsonHistoryAsync(db);
        }

        _initializedDbs[dbKey] = true;
    }

    private void EnsureInitializedSync()
    {
        using var checkScope = _serviceProvider.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
        string dbKey = GetDbCacheKey(checkDb);
        if (_initializedDbs.ContainsKey(dbKey)) return;

        lock (_initLock)
        {
            if (_initializedDbs.ContainsKey(dbKey)) return;
            try
            {
                checkDb.Database.EnsureCreated();
                SaveZonixDbContext.ConfigureWalMode(checkDb);
                EnsureLocalUsersTable(checkDb);
                EnsureQualityUpgradeCacheTable(checkDb);

                if (!checkDb.Downloads.Any())
                {
                    MigrateLegacyJsonHistoryAsync(checkDb).GetAwaiter().GetResult();
                }
                _initializedDbs[dbKey] = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SQLite Init Notice] {ex.Message}");
            }
        }
    }

    private static void EnsureLocalUsersTable(SaveZonixDbContext db)
    {
        try
        {
            db.Database.ExecuteSqlRaw(@"
                CREATE TABLE IF NOT EXISTS ""LocalUsers"" (
                    ""Id"" TEXT NOT NULL CONSTRAINT ""PK_LocalUsers"" PRIMARY KEY,
                    ""FullName"" TEXT NOT NULL,
                    ""Email"" TEXT NOT NULL,
                    ""PasswordHash"" TEXT NULL,
                    ""Role"" TEXT NOT NULL,
                    ""AuthProvider"" TEXT NOT NULL,
                    ""IsVip"" INTEGER NOT NULL,
                    ""VipPlan"" TEXT NOT NULL,
                    ""VipExpiresAt"" TEXT NULL,
                    ""IsActive"" INTEGER NOT NULL,
                    ""EmailConfirmed"" INTEGER NOT NULL,
                    ""EmailVerificationTokenHash"" TEXT NULL,
                    ""EmailVerificationExpiresAt"" TEXT NULL,
                    ""LastLoginAt"" TEXT NULL,
                    ""CreatedAt"" TEXT NOT NULL,
                    ""UpdatedAt"" TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ""IX_LocalUsers_Email"" ON ""LocalUsers"" (""Email"");
            ");
        }
        catch { }
    }

    private static void EnsureQualityUpgradeCacheTable(SaveZonixDbContext db)
    {
        try
        {
            db.Database.ExecuteSqlRaw(@"
                CREATE TABLE IF NOT EXISTS ""QualityUpgradeCache"" (
                    ""OriginalVideoId"" TEXT NOT NULL CONSTRAINT ""PK_QualityUpgradeCache"" PRIMARY KEY,
                    ""UpgradedVideoId"" TEXT NULL,
                    ""UpgradedMaxHeight"" INTEGER NOT NULL DEFAULT 0,
                    ""CheckedAtUtc"" TEXT NOT NULL
                );
            ");
        }
        catch { }
    }

    private static async Task MigrateLegacyJsonHistoryAsync(SaveZonixDbContext db)
    {
        string jsonPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SaveZonix",
            "downloads_history.json");

        if (!File.Exists(jsonPath)) return;

        try
        {
            string json = await File.ReadAllTextAsync(jsonPath);
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
            };
            var legacyList = JsonSerializer.Deserialize<List<DownloadHistory>>(json, options);
            if (legacyList == null || legacyList.Count == 0) return;

            var seenIds = new HashSet<string>(await db.Downloads.Select(d => d.Id).ToListAsync(), StringComparer.OrdinalIgnoreCase);
            int added = 0;

            foreach (var item in legacyList)
            {
                if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Guid.NewGuid().ToString("N");
                if (!seenIds.Add(item.Id)) continue;

                item.AverageSpeedMBps = ClampFiniteSpeed(item.AverageSpeedMBps);
                item.PeakSpeedMBps = ClampFiniteSpeed(item.PeakSpeedMBps);
                db.Downloads.Add(item);
                added++;
            }

            if (added > 0)
            {
                await SaveChangesWithRetryAsync(db);
                Console.WriteLine($"[SQLite Migration] Successfully migrated {added} download record(s) from JSON to SQLite.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SQLite JSON Import Notice] {ex.Message}");
        }
    }

    public async Task<DownloadHistory> CreateOrUpdateDownloadAsync(
        string taskId, string? userId, string? userEmail, string? userName,
        string originalUrl, string title, string fileName, string? thumbnailUrl,
        string platform, string mediaType, string format, string quality,
        string? codec, int durationSeconds, long estimatedBytes, int threads,
        string strategy)
    {
        EnsureInitializedSync();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

            var existing = await db.Downloads.FirstOrDefaultAsync(d => d.Id == taskId);
            if (existing == null)
            {
                existing = new DownloadHistory
                {
                    Id = taskId,
                    UserId = userId,
                    UserEmail = userEmail,
                    UserName = userName,
                    OriginalUrl = SanitizeUrl(SaveZonix.Core.MediaHelper.NormalizeYouTubeSourceUrl(originalUrl, thumbnailUrl)),
                    Title = title,
                    FileName = fileName,
                    ThumbnailUrl = thumbnailUrl,
                    Platform = platform,
                    MediaType = mediaType,
                    Format = format,
                    Quality = string.IsNullOrWhiteSpace(quality) ? "Auto" : quality,
                    Codec = string.IsNullOrWhiteSpace(codec) ? "Probing..." : codec,
                    DurationSeconds = durationSeconds,
                    FileSize = estimatedBytes,
                    ThreadsUsed = threads,
                    DownloadStrategy = strategy,
                    Status = DownloadStatus.Downloading,
                    StartTime = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                db.Downloads.Add(existing);
            }
            else
            {
                existing.Title = title;
                existing.FileName = fileName;
                existing.FileSize = estimatedBytes > 0 ? estimatedBytes : existing.FileSize;
                existing.ThreadsUsed = threads;
                existing.DownloadStrategy = strategy;
                existing.Status = DownloadStatus.Downloading;
                existing.UpdatedAt = DateTime.UtcNow;
            }

            try
            {
                await SaveChangesWithRetryAsync(db);
                return existing;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                await Task.Delay(35 * (attempt + 1));
            }
        }

        return new DownloadHistory { Id = taskId, Title = title, FileName = fileName };
    }

    public Task UpdateProgressAsync(string taskId, DownloadStatus status, long downloadedBytes, double avgSpeed, double peakSpeed, double elapsedSeconds) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = status;
            item.DownloadedBytes = downloadedBytes;
            item.AverageSpeedMBps = ClampFiniteSpeed(avgSpeed);
            item.PeakSpeedMBps = ClampFiniteSpeed(peakSpeed);
            item.DownloadDurationSeconds = ClampFiniteSpeed(elapsedSeconds);
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkCompletedAsync(string taskId, long finalSize, double avgSpeed, double peakSpeed, double totalSeconds) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Completed;
            if (finalSize > 0)
            {
                item.FileSize = finalSize;
                item.DownloadedBytes = finalSize;
            }
            item.AverageSpeedMBps = ClampFiniteSpeed(avgSpeed);
            item.PeakSpeedMBps = ClampFiniteSpeed(peakSpeed);
            item.DownloadDurationSeconds = ClampFiniteSpeed(totalSeconds);
            item.CompletionTime = DateTime.UtcNow;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkCompletedWithValidationAsync(string taskId, long finalSize, double avgSpeed, double peakSpeed, double totalSeconds, string validationStatus, string validationDetails, double probedDuration, string audioVideoDetails, string? resolvedQuality = null, string? resolvedCodec = null) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Completed;
            if (finalSize > 0)
            {
                item.FileSize = finalSize;
                item.DownloadedBytes = finalSize;
            }
            if (!string.IsNullOrWhiteSpace(resolvedQuality))
                item.Quality = resolvedQuality;
            if (!string.IsNullOrWhiteSpace(resolvedCodec))
                item.Codec = resolvedCodec;
            item.AverageSpeedMBps = ClampFiniteSpeed(avgSpeed);
            item.PeakSpeedMBps = ClampFiniteSpeed(peakSpeed);
            item.DownloadDurationSeconds = ClampFiniteSpeed(totalSeconds);
            item.ValidationStatus = validationStatus;
            item.ValidationDetails = validationDetails;
            item.ProbedDurationSeconds = ClampFiniteSpeed(probedDuration);
            item.AudioVideoDetails = audioVideoDetails;
            item.CompletionTime = DateTime.UtcNow;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkCorruptedAsync(string taskId, string errorReason, string validationStatus, string validationDetails, int retryCount) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Corrupted;
            item.ErrorReason = errorReason;
            item.ValidationStatus = validationStatus;
            item.ValidationDetails = validationDetails;
            item.RetryCount = retryCount;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkRetryingAsync(string taskId, int retryCount, string retryReason) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Retrying;
            item.RetryCount = retryCount;
            item.ErrorReason = retryReason;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkFailedAsync(string taskId, string errorReason) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Failed;
            item.ErrorReason = errorReason;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public Task MarkCancelledAsync(string taskId) =>
        MutateDownloadAsync(taskId, item =>
        {
            item.Status = DownloadStatus.Cancelled;
            item.UpdatedAt = DateTime.UtcNow;
        });

    public async Task<int> ReconcileOrphanedDownloadsAsync(ISet<string>? activeTaskIds = null)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var orphaned = await db.Downloads
            .Where(d => d.Status == DownloadStatus.Downloading || d.Status == DownloadStatus.Retrying || d.Status == DownloadStatus.Resolving)
            .ToListAsync();

        int count = 0;
        foreach (var item in orphaned)
        {
            if (activeTaskIds == null || !activeTaskIds.Contains(item.Id))
            {
                item.Status = DownloadStatus.Cancelled;
                item.ErrorReason = "Session interrupted on application restart";
                item.UpdatedAt = DateTime.UtcNow;
                count++;
            }
        }

        if (count > 0)
        {
            await SaveChangesWithRetryAsync(db);
        }
        return count;
    }

    public async Task<(List<DownloadHistory> Items, int TotalCount)> GetUserDownloadsAsync(string userId, int page, int pageSize, string? search, string? status, string? platform)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var query = db.Downloads.AsNoTracking().Where(d => d.UserId == userId);
        return await ExecutePagedQueryAsync(query, page, pageSize, search, status, platform);
    }

    public async Task<(List<DownloadHistory> Items, int TotalCount)> GetGuestDownloadsAsync(int page, int pageSize, string? search, string? status, string? platform)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var query = db.Downloads.AsNoTracking().Where(d => string.IsNullOrEmpty(d.UserId));
        return await ExecutePagedQueryAsync(query, page, pageSize, search, status, platform);
    }

    public async Task<(List<DownloadHistory> Items, int TotalCount)> GetAllDownloadsAsync(int page, int pageSize, string? search, string? status, string? platform, string? userEmail)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var query = db.Downloads.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(userEmail))
        {
            string pattern = $"%{EscapeLike(userEmail.Trim())}%";
            query = query.Where(d => d.UserEmail != null && EF.Functions.Like(d.UserEmail, pattern));
        }

        return await ExecutePagedQueryAsync(query, page, pageSize, search, status, platform);
    }

    public async Task<(int TotalCount, int CompletedCount, long TotalBytes)> GetUserAggregateStatsAsync(string userId)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var userQuery = db.Downloads.AsNoTracking().Where(d => d.UserId == userId);
        int totalCount = await userQuery.CountAsync();
        int completedCount = await userQuery.CountAsync(d => d.Status == DownloadStatus.Completed);
        long totalBytes = await userQuery
            .Where(d => d.Status == DownloadStatus.Completed)
            .SumAsync(d => (long?)d.DownloadedBytes) ?? 0L;

        return (totalCount, completedCount, totalBytes);
    }

    private static async Task<(List<DownloadHistory> Items, int TotalCount)> ExecutePagedQueryAsync(
        IQueryable<DownloadHistory> query,
        int page,
        int pageSize,
        string? search,
        string? status,
        string? platform)
    {
        int safePage = Math.Max(1, page);
        int safePageSize = Math.Clamp(pageSize, 1, 1000);

        if (!string.IsNullOrWhiteSpace(search))
        {
            string pattern = $"%{EscapeLike(search.Trim())}%";
            query = query.Where(d =>
                EF.Functions.Like(d.Title, pattern) ||
                EF.Functions.Like(d.FileName, pattern) ||
                EF.Functions.Like(d.OriginalUrl, pattern));
        }

        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<DownloadStatus>(status, true, out var parsedStatus))
        {
            query = query.Where(d => d.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(platform))
        {
            string plat = platform.Trim();
            query = query.Where(d => EF.Functions.Like(d.Platform, EscapeLike(plat)));
        }

        int total = await query.CountAsync();
        var items = await query
            .OrderByDescending(d => d.CreatedAt)
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .ToListAsync();

        return (items, total);
    }

    public async Task<DownloadHistory?> GetDownloadByIdAsync(string id)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
        return await db.Downloads.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id);
    }

    public async Task<bool> DeleteDownloadAsync(string id, string? userId = null)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var item = await db.Downloads.FirstOrDefaultAsync(d => d.Id == id);
        if (item == null) return false;

        if (!string.IsNullOrEmpty(userId) &&
            !string.IsNullOrEmpty(item.UserId) &&
            !string.Equals(item.UserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        db.Downloads.Remove(item);
        var chunks = await db.Chunks.Where(c => c.TaskId == id).ToListAsync();
        if (chunks.Count > 0) db.Chunks.RemoveRange(chunks);

        await SaveChangesWithRetryAsync(db);
        return true;
    }

    public async Task<bool> ClearAllDownloadsAsync(string? userId = null)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        if (!string.IsNullOrWhiteSpace(userId))
        {
            var userDownloads = await db.Downloads.Where(d => d.UserId == userId).ToListAsync();
            if (userDownloads.Count == 0) return true;
            var taskIds = userDownloads.Select(d => d.Id).ToList();
            var userChunks = await db.Chunks.Where(c => taskIds.Contains(c.TaskId)).ToListAsync();
            if (userChunks.Count > 0) db.Chunks.RemoveRange(userChunks);
            db.Downloads.RemoveRange(userDownloads);
        }
        else
        {
            db.Downloads.RemoveRange(db.Downloads);
            db.Chunks.RemoveRange(db.Chunks);
        }

        await SaveChangesWithRetryAsync(db);
        return true;
    }

    /// <summary>
    /// Redacts auth/token query parameters while preserving essential media parameters such as YouTube's ?v= and ?list=.
    /// </summary>
    public string SanitizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        string trimmed = url.Trim();

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
            return trimmed;

        var qs = HttpUtility.ParseQueryString(uri.Query);
        var preserved = new List<string>();
        foreach (string? key in qs.AllKeys)
        {
            if (string.IsNullOrEmpty(key) || SensitiveQueryParams.Contains(key))
                continue;

            string? val = qs[key];
            if (val != null)
                preserved.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(val)}");
        }

        var builder = new UriBuilder(uri)
        {
            Query = string.Join("&", preserved),
            Fragment = string.Empty
        };
        return builder.Uri.AbsoluteUri;
    }

    public async Task SaveChunkProgressAsync(string taskId, int chunkIndex, long rangeStart, long rangeEnd, long bytesWritten, bool isCompleted, string? localTempPath)
    {
        EnsureInitializedSync();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

            var chunk = await db.Chunks.FirstOrDefaultAsync(c => c.TaskId == taskId && c.ChunkIndex == chunkIndex);
            if (chunk == null)
            {
                chunk = new DownloadChunkRecord
                {
                    TaskId = taskId,
                    ChunkIndex = chunkIndex,
                    RangeStart = rangeStart,
                    RangeEnd = rangeEnd,
                    BytesWritten = bytesWritten,
                    IsCompleted = isCompleted,
                    LocalTempPath = localTempPath,
                    UpdatedAt = DateTime.UtcNow
                };
                db.Chunks.Add(chunk);
            }
            else
            {
                chunk.BytesWritten = bytesWritten;
                chunk.IsCompleted = isCompleted;
                chunk.LocalTempPath = localTempPath ?? chunk.LocalTempPath;
                chunk.UpdatedAt = DateTime.UtcNow;
            }

            try
            {
                await SaveChangesWithRetryAsync(db);
                return;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                await Task.Delay(35 * (attempt + 1));
            }
        }
    }

    public async Task<List<DownloadChunkRecord>> GetChunkRecordsAsync(string taskId)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
        return await db.Chunks.AsNoTracking().Where(c => c.TaskId == taskId).OrderBy(c => c.ChunkIndex).ToListAsync();
    }

    private async Task MutateDownloadAsync(string taskId, Action<DownloadHistory> mutate)
    {
        EnsureInitializedSync();
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

        var item = await db.Downloads.FirstOrDefaultAsync(d => d.Id == taskId);
        if (item == null) return;

        mutate(item);
        await SaveChangesWithRetryAsync(db);
    }

    private static async Task SaveChangesWithRetryAsync(SaveZonixDbContext db)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                return; // Row deleted concurrently
            }
            catch (DbUpdateException ex) when (IsSqliteBusy(ex) && attempt < 3)
            {
                await Task.Delay(50 * (attempt + 1));
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5 && attempt < 3)
            {
                await Task.Delay(50 * (attempt + 1));
            }
        }
    }

    private static bool IsSqliteBusy(DbUpdateException ex) =>
        ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 5 || sqlEx.SqliteErrorCode == 6);

    private static double ClampFiniteSpeed(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? 0 : value;

    private static string EscapeLike(string value) =>
        value.Replace("%", "\\%").Replace("_", "\\_");

    public async Task<QualityUpgradeCacheEntry?> GetQualityUpgradeCacheAsync(string originalVideoId, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(originalVideoId)) return null;
        EnsureInitializedSync();

        string key = originalVideoId.Trim();
        TimeSpan ttl = maxAge ?? TimeSpan.FromDays(7);

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
            var entry = await db.QualityUpgradeCache
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.OriginalVideoId == key);

            if (entry == null) return null;

            if (!DateTime.TryParse(
                    entry.CheckedAtUtc,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var checkedAt))
            {
                return null;
            }

            if (DateTime.UtcNow - checkedAt.ToUniversalTime() > ttl)
                return null;

            return entry;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[QualityUpgradeCache Read Notice] {ex.Message}");
            return null;
        }
    }

    public async Task SaveQualityUpgradeCacheAsync(string originalVideoId, string? upgradedVideoId, int upgradedMaxHeight)
    {
        if (string.IsNullOrWhiteSpace(originalVideoId)) return;
        EnsureInitializedSync();

        string key = originalVideoId.Trim();
        string? normalizedTarget = string.IsNullOrWhiteSpace(upgradedVideoId) ? null : upgradedVideoId.Trim();
        string nowIso = DateTime.UtcNow.ToString("O");

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();

                var existing = await db.QualityUpgradeCache.FirstOrDefaultAsync(e => e.OriginalVideoId == key);
                if (existing == null)
                {
                    db.QualityUpgradeCache.Add(new QualityUpgradeCacheEntry
                    {
                        OriginalVideoId = key,
                        UpgradedVideoId = normalizedTarget,
                        UpgradedMaxHeight = Math.Max(0, upgradedMaxHeight),
                        CheckedAtUtc = nowIso
                    });
                }
                else
                {
                    existing.UpgradedVideoId = normalizedTarget;
                    existing.UpgradedMaxHeight = Math.Max(0, upgradedMaxHeight);
                    existing.CheckedAtUtc = nowIso;
                }

                await SaveChangesWithRetryAsync(db);
                return;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                await Task.Delay(35 * (attempt + 1));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[QualityUpgradeCache Write Notice] {ex.Message}");
                return;
            }
        }
    }
}
