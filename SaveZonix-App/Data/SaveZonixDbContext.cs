using System;
using System.IO;
using Microsoft.EntityFrameworkCore;
using StreamHelper.Data;

namespace SaveZonix.Data;

public class SaveZonixDbContext : DbContext
{
    public DbSet<DownloadHistory> Downloads { get; set; } = null!;
    public DbSet<DownloadChunkRecord> Chunks { get; set; } = null!;
    public DbSet<MediaConversionTask> Conversions { get; set; } = null!;
    public DbSet<AdminSetting> AdminSettings { get; set; } = null!;
    public DbSet<AuditLog> AuditLogs { get; set; } = null!;
    public DbSet<LocalUser> LocalUsers { get; set; } = null!;
    public DbSet<QualityUpgradeCacheEntry> QualityUpgradeCache { get; set; } = null!;

    public SaveZonixDbContext(DbContextOptions<SaveZonixDbContext> options) : base(options)
    {
    }

    public static string GetDatabasePath()
    {
        string? envDataDir = Environment.GetEnvironmentVariable("SAVEZONIX_DATA_DIR");
        string dir = !string.IsNullOrWhiteSpace(envDataDir)
            ? Path.GetFullPath(envDataDir.Trim())
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaveZonix");

        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        return Path.Combine(dir, "savezonix.db");
    }

    public static void ConfigureWalMode(DbContext db)
    {
        try
        {
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
        }
        catch { }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<DownloadHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => e.OriginalUrl);
        });

        modelBuilder.Entity<DownloadChunkRecord>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.TaskId, e.ChunkIndex }).IsUnique();
        });

        modelBuilder.Entity<MediaConversionTask>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<AdminSetting>(entity =>
        {
            entity.HasKey(e => e.Key);
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Timestamp);
            entity.HasIndex(e => e.Action);
        });

        modelBuilder.Entity<LocalUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Email).IsUnique();
        });

        modelBuilder.Entity<QualityUpgradeCacheEntry>(entity =>
        {
            entity.ToTable("QualityUpgradeCache");
            entity.HasKey(e => e.OriginalVideoId);
        });
    }
}
