using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SaveZonix.Data;
using SaveZonix.Services;
using StreamHelper.Data;
using Xunit;

namespace SaveZonix.Tests;

public class SqlitePersistenceTests
{
    [Fact]
    public async Task SqliteHistoryService_PerformsFullLifecycle_Successfully()
    {
        string testDbPath = Path.Combine(Path.GetTempPath(), $"savezonix_test_{Guid.NewGuid():N}.db");

        var services = new ServiceCollection();
        services.AddDbContext<SaveZonixDbContext>(options =>
        {
            options.UseSqlite($"Data Source={testDbPath}");
        });
        services.AddScoped<SqliteDownloadHistoryService>();

        await using var provider = services.BuildServiceProvider();

        try
        {
            // Initialize Database
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
                await db.Database.EnsureCreatedAsync();
            }

            var service = new SqliteDownloadHistoryService(provider);
            string taskId = "test_task_" + Guid.NewGuid().ToString("N");

            // 1. Create task
            var record = await service.CreateOrUpdateDownloadAsync(
                taskId, "user_123", "tester@savezonix.com", "Tester",
                "https://commondatastorage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4",
                "Big Buck Bunny Sample", "BigBuckBunny.mp4", null,
                "Web Stream", "Video", "MP4", "1080p", "H.264",
                600, 10485760, 16, "Turbo Range");

            Assert.NotNull(record);
            Assert.Equal(taskId, record.Id);
            Assert.Equal(DownloadStatus.Downloading, record.Status);

            // 2. Update progress
            await service.UpdateProgressAsync(taskId, DownloadStatus.Downloading, 5242880, 18.5, 24.2, 0.5);
            var updated = await service.GetDownloadByIdAsync(taskId);
            Assert.NotNull(updated);
            Assert.Equal(5242880, updated.DownloadedBytes);
            Assert.Equal(18.5, updated.AverageSpeedMBps);

            // 3. Save chunks for pause / resume
            await service.SaveChunkProgressAsync(taskId, 0, 0, 2097151, 2097152, true, "chunk_000000.part");
            await service.SaveChunkProgressAsync(taskId, 1, 2097152, 4194303, 1048576, false, "chunk_000001.part");

            var chunks = await service.GetChunkRecordsAsync(taskId);
            Assert.Equal(2, chunks.Count);
            Assert.True(chunks[0].IsCompleted);
            Assert.False(chunks[1].IsCompleted);
            Assert.Equal(1048576, chunks[1].BytesWritten);

            // 4. Mark completed
            await service.MarkCompletedAsync(taskId, 10485760, 22.0, 28.5, 1.2);
            var completed = await service.GetDownloadByIdAsync(taskId);
            Assert.NotNull(completed);
            Assert.Equal(DownloadStatus.Completed, completed.Status);
            Assert.Equal(10485760, completed.FileSize);
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
        }
    }

    [Fact]
    public async Task QualityUpgradeCache_PersistsEnforces7DayTtlAndAutoCreatesMissingTable()
    {
        string testDbPath = Path.Combine(Path.GetTempPath(), $"savezonix_upcache_{Guid.NewGuid():N}.db");

        // Pre-create a legacy DB missing QualityUpgradeCache table to test migration guard
        using (var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={testDbPath}"))
        {
            await rawConn.OpenAsync();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = @"CREATE TABLE ""Downloads"" (""Id"" TEXT PRIMARY KEY, ""OriginalUrl"" TEXT NOT NULL, ""Title"" TEXT NOT NULL, ""FileName"" TEXT NOT NULL);";
            await cmd.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddDbContext<SaveZonixDbContext>(options => options.UseSqlite($"Data Source={testDbPath}"));
        services.AddScoped<SqliteDownloadHistoryService>();
        await using var provider = services.BuildServiceProvider();

        try
        {
            var service = new SqliteDownloadHistoryService(provider);

            // Cache miss initially
            Assert.Null(await service.GetQualityUpgradeCacheAsync("orig_1080"));

            // Store positive upgrade
            await service.SaveQualityUpgradeCacheAsync("orig_1080", "upgr_4k", 2160);
            var hit = await service.GetQualityUpgradeCacheAsync("orig_1080");
            Assert.NotNull(hit);
            Assert.Equal("upgr_4k", hit.UpgradedVideoId);
            Assert.Equal(2160, hit.UpgradedMaxHeight);

            // Store negative lookup too (no upgrade found)
            await service.SaveQualityUpgradeCacheAsync("orig_no4k", null, 0);
            var negHit = await service.GetQualityUpgradeCacheAsync("orig_no4k");
            Assert.NotNull(negHit);
            Assert.Null(negHit.UpgradedVideoId);
            Assert.Equal(0, negHit.UpgradedMaxHeight);

            // Expire entry older than 7 days
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SaveZonixDbContext>();
                var row = await db.QualityUpgradeCache.FirstAsync(e => e.OriginalVideoId == "orig_1080");
                row.CheckedAtUtc = DateTime.UtcNow.AddDays(-8).ToString("O");
                await db.SaveChangesAsync();
            }

            Assert.Null(await service.GetQualityUpgradeCacheAsync("orig_1080"));
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { if (File.Exists(testDbPath)) File.Delete(testDbPath); } catch { }
        }
    }
}
