using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using SaveZonix.Core;
using SaveZonix.Models;

namespace SaveZonix.Services;

public class MongoDbAnalyticsService : IDownloadAnalyticsService
{
    private const int MaxRingBufferEntries = 1000;
    private readonly IConfiguration _config;
    private readonly ILogger<MongoDbAnalyticsService> _logger;
    private readonly IMongoDatabase? _database;
    private readonly IMongoCollection<DownloadRecord>? _downloadsCollection;
    private readonly IMongoCollection<ErrorDiagnosticLog>? _errorLogsCollection;
    private readonly IMongoCollection<SaveZonixUser>? _usersCollection;
    private readonly IMongoCollection<PlatformSettings>? _settingsCollection;
    private readonly IMongoCollection<SiteRule>? _siteRulesCollection;
    private readonly IMongoCollection<SecurityLog>? _securityLogsCollection;
    private readonly IMongoCollection<PlatformInfo>? _platformsCollection;
    private readonly bool _isMongoConnected = false;
    private readonly Lazy<Task> _initTask;

    private static readonly object _cacheLock = new();
    private static readonly LinkedList<DownloadRecord> _cachedLogs = new();
    private static readonly LinkedList<ErrorDiagnosticLog> _cachedErrorLogs = new();
    private static readonly ConcurrentDictionary<string, SaveZonixUser> _cachedUsers = new();
    private static PlatformSettings _settings = new();
    private static readonly ConcurrentDictionary<string, (int Count, DateTime Date)> _guestQuotas = new();

    public MongoDbAnalyticsService(
        IConfiguration config,
        ILogger<MongoDbAnalyticsService> logger,
        IMongoDatabase? mongoDb = null)
    {
        _config = config;
        _logger = logger;

        if (mongoDb != null)
        {
            _database = mongoDb;
            _isMongoConnected = true;
        }
        else
        {
            string? connStr = config["MongoDb:ConnectionString"]
                ?? config.GetConnectionString("MongoDb")
                ?? Environment.GetEnvironmentVariable("MONGO_URI")
                ?? Environment.GetEnvironmentVariable("MONGODB_URI");

            if (!string.IsNullOrWhiteSpace(connStr))
            {
                try
                {
                    string dbName = config["MongoDb:DatabaseName"] ?? "SaveZonixDb";
                    var mongoSettings = MongoClientSettings.FromConnectionString(connStr);
                    mongoSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(8);
                    mongoSettings.ConnectTimeout = TimeSpan.FromSeconds(8);

                    var client = new MongoClient(mongoSettings);
                    _database = client.GetDatabase(dbName);
                    _isMongoConnected = true;
                    Console.WriteLine($"[MongoDB Driver] Connected to MongoDB: {dbName}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("MongoDB Driver connection notice: {Message}", ex.Message);
                }
            }
        }

        if (_database != null)
        {
            _downloadsCollection = _database.GetCollection<DownloadRecord>("downloads");
            _errorLogsCollection = _database.GetCollection<ErrorDiagnosticLog>("error_diagnostics");
            _usersCollection = _database.GetCollection<SaveZonixUser>("users");
            _settingsCollection = _database.GetCollection<PlatformSettings>("settings");
            _siteRulesCollection = _database.GetCollection<SiteRule>("site_rules");
            _securityLogsCollection = _database.GetCollection<SecurityLog>("security_logs");
            _platformsCollection = _database.GetCollection<PlatformInfo>("platforms");
        }

        _initTask = new Lazy<Task>(LoadInitialDataFromMongoAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private Task EnsureInitializedAsync() => _isMongoConnected ? _initTask.Value : Task.CompletedTask;

    private async Task LoadInitialDataFromMongoAsync()
    {
        if (!_isMongoConnected || _database == null) return;

        try
        {
            if (_settingsCollection != null)
            {
                var s = await _settingsCollection.Find(_ => true).FirstOrDefaultAsync();
                if (s != null) _settings = s;
            }

            if (_usersCollection != null)
            {
                var uList = await _usersCollection.Find(_ => true).ToListAsync();
                foreach (var u in uList)
                {
                    if (!string.IsNullOrEmpty(u.Email)) _cachedUsers[u.Email.ToLowerInvariant()] = u;
                }
            }

            if (_downloadsCollection != null)
            {
                var dList = await _downloadsCollection.Find(_ => true).SortByDescending(x => x.CreatedAt).Limit(200).ToListAsync();
                foreach (var d in dList.OrderBy(x => x.CreatedAt))
                {
                    AddBoundedDownloadLog(d);
                }
            }

            if (_errorLogsCollection != null)
            {
                var eList = await _errorLogsCollection.Find(_ => true).SortByDescending(x => x.Timestamp).Limit(200).ToListAsync();
                foreach (var e in eList.OrderBy(x => x.Timestamp))
                {
                    AddBoundedErrorLog(e);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Initial data sync from MongoDB notice: {Message}", ex.Message);
        }
    }

    private static void AddBoundedDownloadLog(DownloadRecord record)
    {
        lock (_cacheLock)
        {
            _cachedLogs.AddFirst(record);
            while (_cachedLogs.Count > MaxRingBufferEntries) _cachedLogs.RemoveLast();
        }
    }

    private static void AddBoundedErrorLog(ErrorDiagnosticLog log)
    {
        lock (_cacheLock)
        {
            _cachedErrorLogs.AddFirst(log);
            while (_cachedErrorLogs.Count > MaxRingBufferEntries) _cachedErrorLogs.RemoveLast();
        }
    }

    private static List<DownloadRecord> SnapshotDownloadLogs()
    {
        lock (_cacheLock)
        {
            return _cachedLogs.ToList();
        }
    }

    private static List<ErrorDiagnosticLog> SnapshotErrorLogs()
    {
        lock (_cacheLock)
        {
            return _cachedErrorLogs.ToList();
        }
    }

    public async Task LogDownloadAsync(DownloadRecord record)
    {
        AddBoundedDownloadLog(record);

        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                await _downloadsCollection.InsertOneAsync(record);
                Console.WriteLine($"[MongoDB] Recorded download into SaveZonixDb.downloads: {record.VideoTitle}");
            }
            catch (Exception ex)
            {
                _logger.LogError("Error recording download to MongoDB: {Message}", ex.Message);
            }
        }
    }

    public async Task<List<DownloadRecord>> GetRecentLogsAsync(int limit = 50, string? search = null)
    {
        await EnsureInitializedAsync();
        int boundedLimit = Math.Clamp(limit, 1, 500);

        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                var filterBuilder = Builders<DownloadRecord>.Filter;
                var filter = filterBuilder.Empty;

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var escaped = Regex.Escape(search.Trim());
                    var regex = new BsonRegularExpression(escaped, "i");
                    filter = filterBuilder.Or(
                        filterBuilder.Regex(x => x.VideoTitle, regex),
                        filterBuilder.Regex(x => x.OriginalUrl, regex),
                        filterBuilder.Regex(x => x.UserIp, regex),
                        filterBuilder.Regex(x => x.Platform, regex)
                    );
                }

                return await _downloadsCollection.Find(filter)
                    .SortByDescending(x => x.CreatedAt)
                    .Limit(boundedLimit)
                    .ToListAsync();
            }
            catch { }
        }

        var query = SnapshotDownloadLogs().AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            search = search.Trim().ToLowerInvariant();
            query = query.Where(x =>
                (x.VideoTitle?.ToLowerInvariant().Contains(search) == true) ||
                (x.OriginalUrl?.ToLowerInvariant().Contains(search) == true) ||
                (x.UserIp?.Contains(search) == true) ||
                (x.Platform?.ToLowerInvariant().Contains(search) == true));
        }

        return query.OrderByDescending(x => x.CreatedAt).Take(boundedLimit).ToList();
    }

    public async Task LogErrorDiagnosticAsync(ErrorDiagnosticLog errorLog)
    {
        errorLog.Timestamp = DateTime.UtcNow;
        if (string.IsNullOrEmpty(errorLog.AppVersion)) errorLog.AppVersion = Zonix.Core.MediaValidator.CurrentAppVersion;
        if (string.IsNullOrEmpty(errorLog.SystemVersion)) errorLog.SystemVersion = Zonix.Core.MediaValidator.CurrentSystemVersion;
        AddBoundedErrorLog(errorLog);

        if (_isMongoConnected && _errorLogsCollection != null)
        {
            try
            {
                await _errorLogsCollection.InsertOneAsync(errorLog);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error persisting diagnostic log to MongoDB: {Message}", ex.Message);
            }
        }
    }

    public async Task<List<ErrorDiagnosticLog>> GetRecentErrorDiagnosticsAsync(int limit = 50, string? search = null)
    {
        await EnsureInitializedAsync();
        int boundedLimit = Math.Clamp(limit, 1, 500);

        if (_isMongoConnected && _errorLogsCollection != null)
        {
            try
            {
                var fb = Builders<ErrorDiagnosticLog>.Filter;
                var filter = fb.Empty;
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var rx = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
                    filter = fb.Or(
                        fb.Regex(e => e.Url, rx),
                        fb.Regex(e => e.ErrorMessage, rx),
                        fb.Regex(e => e.ErrorType, rx));
                }
                return await _errorLogsCollection.Find(filter).SortByDescending(e => e.Timestamp).Limit(boundedLimit).ToListAsync();
            }
            catch { }
        }

        var query = SnapshotErrorLogs().AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(e => e.Url.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                     e.ErrorMessage.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                     e.ErrorType.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
        return query.OrderByDescending(e => e.Timestamp).Take(boundedLimit).ToList();
    }

    public async Task<List<DownloadRecord>> GetDiagnosticDownloadRecordsAsync(int limit = 100, string? status = null, string? search = null)
    {
        await EnsureInitializedAsync();
        int boundedLimit = Math.Clamp(limit, 1, 500);

        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                var fb = Builders<DownloadRecord>.Filter;
                var filters = new List<FilterDefinition<DownloadRecord>>();

                if (!string.IsNullOrWhiteSpace(status))
                {
                    var rxStatus = new BsonRegularExpression($"^{Regex.Escape(status.Trim())}$", "i");
                    filters.Add(fb.Or(
                        fb.Regex(d => d.Status, rxStatus),
                        fb.Regex(d => d.ValidationStatus, rxStatus)));
                }

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var rx = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
                    filters.Add(fb.Or(
                        fb.Regex(d => d.VideoTitle, rx),
                        fb.Regex(d => d.OriginalUrl, rx),
                        fb.Regex(d => d.Platform, rx),
                        fb.Regex(d => d.CorruptionReason, rx)));
                }

                var combined = filters.Count > 0 ? fb.And(filters) : fb.Empty;
                return await _downloadsCollection.Find(combined).SortByDescending(d => d.CreatedAt).Limit(boundedLimit).ToListAsync();
            }
            catch { }
        }

        var query = SnapshotDownloadLogs().AsEnumerable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(d => d.Status.Equals(status, StringComparison.OrdinalIgnoreCase) || d.ValidationStatus.Equals(status, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(d => (d.VideoTitle != null && d.VideoTitle.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                                     (d.OriginalUrl != null && d.OriginalUrl.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                                     (d.Platform != null && d.Platform.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                                     (d.CorruptionReason != null && d.CorruptionReason.Contains(search, StringComparison.OrdinalIgnoreCase)));
        }
        return query.OrderByDescending(d => d.CreatedAt).Take(boundedLimit).ToList();
    }

    public async Task<AnalyticsSummary> GetAnalyticsSummaryAsync()
    {
        await EnsureInitializedAsync();

        var localLogs = SnapshotDownloadLogs();
        var localErrors = SnapshotErrorLogs();
        long totalDownloads = localLogs.Count;
        long totalBytes = localLogs.Sum(x => x.FileSizeBytes);
        var today = DateTime.UtcNow.Date;
        int todayCount = localLogs.Count(x => x.CreatedAt.Date == today);
        long totalUsers = _cachedUsers.Count;

        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                totalDownloads = await _downloadsCollection.CountDocumentsAsync(_ => true);
                todayCount = (int)await _downloadsCollection.CountDocumentsAsync(Builders<DownloadRecord>.Filter.Gte(x => x.CreatedAt, today));
                if (_usersCollection != null)
                {
                    totalUsers = await _usersCollection.CountDocumentsAsync(_ => true);
                }

                var totalsAgg = await _downloadsCollection.Aggregate()
                    .Group(new BsonDocument
                    {
                        { "_id", BsonNull.Value },
                        { "totalBytes", new BsonDocument("$sum", "$FileSizeBytes") },
                        { "passed", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$ValidationStatus", "Passed" }), 1, 0 })) },
                        { "corrupted", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$ValidationStatus", "Corrupted" }), 1, 0 })) },
                        { "failed", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray { new BsonDocument("$in", new BsonArray { "$Status", new BsonArray { "Failed", "Error" } }), 1, 0 })) }
                    })
                    .FirstOrDefaultAsync();

                long aggBytes = totalsAgg != null && totalsAgg.Contains("totalBytes") ? totalsAgg["totalBytes"].ToInt64() : 0;
                long aggPassed = totalsAgg != null && totalsAgg.Contains("passed") ? totalsAgg["passed"].ToInt64() : 0;
                long aggCorrupted = totalsAgg != null && totalsAgg.Contains("corrupted") ? totalsAgg["corrupted"].ToInt64() : 0;
                long aggFailed = totalsAgg != null && totalsAgg.Contains("failed") ? totalsAgg["failed"].ToInt64() : 0;

                var recentLogs = await _downloadsCollection.Find(_ => true).SortByDescending(x => x.CreatedAt).Limit(50).ToListAsync();
                var recentErrs = _errorLogsCollection != null
                    ? await _errorLogsCollection.Find(_ => true).SortByDescending(e => e.Timestamp).Limit(30).ToListAsync()
                    : localErrors.Take(30).ToList();

                var platformGroups = recentLogs
                    .GroupBy(x => string.IsNullOrWhiteSpace(x.Platform) ? "Web Stream" : x.Platform)
                    .ToDictionary(g => g.Key, g => g.Count());

                return new AnalyticsSummary
                {
                    TotalDownloads = totalDownloads,
                    TotalBandwidthBytes = aggBytes,
                    FormattedTotalBandwidth = FormatBytes(aggBytes),
                    TotalUsers = totalUsers,
                    TodayDownloads = todayCount,
                    TotalPassedValidation = aggPassed,
                    TotalCorrupted = aggCorrupted,
                    TotalFailed = aggFailed,
                    PlatformBreakdown = platformGroups,
                    RecentLogs = recentLogs,
                    RecentErrors = recentErrs,
                    Settings = _settings,
                    AppVersion = Zonix.Core.MediaValidator.CurrentAppVersion,
                    SystemVersion = Zonix.Core.MediaValidator.CurrentSystemVersion
                };
            }
            catch { }
        }

        var fallbackLogs = localLogs.OrderByDescending(x => x.CreatedAt).ToList();
        var pGroups = fallbackLogs
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Platform) ? "Web Stream" : x.Platform)
            .ToDictionary(g => g.Key, g => g.Count());

        return new AnalyticsSummary
        {
            TotalDownloads = totalDownloads,
            TotalBandwidthBytes = totalBytes,
            FormattedTotalBandwidth = FormatBytes(totalBytes),
            TotalUsers = totalUsers,
            TodayDownloads = todayCount,
            TotalPassedValidation = fallbackLogs.Count(x => string.Equals(x.ValidationStatus, "Passed", StringComparison.OrdinalIgnoreCase)),
            TotalCorrupted = fallbackLogs.Count(x => string.Equals(x.ValidationStatus, "Corrupted", StringComparison.OrdinalIgnoreCase)),
            TotalFailed = fallbackLogs.Count(x => x.Status is "Failed" or "Error"),
            PlatformBreakdown = pGroups,
            RecentLogs = fallbackLogs.Take(50).ToList(),
            RecentErrors = localErrors.OrderByDescending(e => e.Timestamp).Take(30).ToList(),
            Settings = _settings,
            AppVersion = Zonix.Core.MediaValidator.CurrentAppVersion,
            SystemVersion = Zonix.Core.MediaValidator.CurrentSystemVersion
        };
    }

    public async Task<PlatformSettings> GetSettingsAsync()
    {
        await EnsureInitializedAsync();
        return _settings;
    }

    public async Task<PlatformSettings> UpdateSettingsAsync(PlatformSettings settings)
    {
        settings.UpdatedAt = DateTime.UtcNow;
        _settings = settings;

        if (_isMongoConnected && _settingsCollection != null)
        {
            try
            {
                var existing = await _settingsCollection.Find(_ => true).FirstOrDefaultAsync();
                if (existing != null && !string.IsNullOrEmpty(existing.Id))
                {
                    settings.Id = existing.Id;
                    await _settingsCollection.ReplaceOneAsync(
                        s => s.Id == existing.Id,
                        settings,
                        new ReplaceOptions { IsUpsert = true });
                }
                else
                {
                    await _settingsCollection.InsertOneAsync(settings);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Error saving settings to MongoDB: {Message}", ex.Message);
            }
        }

        return _settings;
    }

    private static void PruneExpiredQuotas()
    {
        if (_guestQuotas.Count < 1000) return;
        var today = DateTime.UtcNow.Date;
        foreach (var kv in _guestQuotas)
        {
            if (kv.Value.Date.Date != today) _guestQuotas.TryRemove(kv.Key, out _);
        }
    }

    public Task<bool> CanGuestDownloadAsync(string ipAddress)
    {
        if (!_settings.AllowGuestDownloads) return Task.FromResult(false);
        PruneExpiredQuotas();

        var today = DateTime.UtcNow.Date;
        if (_guestQuotas.TryGetValue(ipAddress, out var quota))
        {
            if (quota.Date.Date != today)
            {
                _guestQuotas[ipAddress] = (0, today);
                return Task.FromResult(true);
            }
            return Task.FromResult(quota.Count < _settings.GuestDailyDownloadLimit);
        }

        return Task.FromResult(true);
    }

    public Task RecordGuestDownloadAsync(string ipAddress)
    {
        PruneExpiredQuotas();
        var today = DateTime.UtcNow.Date;
        _guestQuotas.AddOrUpdate(ipAddress,
            (1, today),
            (_, old) => old.Date.Date == today ? (old.Count + 1, today) : (1, today));
        return Task.CompletedTask;
    }

    public Task<int> GetGuestRemainingDownloadsAsync(string ipAddress)
    {
        if (!_settings.AllowGuestDownloads) return Task.FromResult(0);
        var today = DateTime.UtcNow.Date;
        if (_guestQuotas.TryGetValue(ipAddress, out var quota) && quota.Date.Date == today)
        {
            return Task.FromResult(Math.Max(0, _settings.GuestDailyDownloadLimit - quota.Count));
        }
        return Task.FromResult(_settings.GuestDailyDownloadLimit);
    }

    private static FilterDefinition<SaveZonixUser> BuildEmailMatchFilter(string normalizedEmail)
    {
        var exactRx = new BsonRegularExpression($"^{Regex.Escape(normalizedEmail)}$", "i");
        var fb = Builders<SaveZonixUser>.Filter;
        return fb.Or(
            fb.Regex(u => u.Email, exactRx),
            fb.Regex("email", exactRx));
    }

    public async Task<SaveZonixUser?> FindUserByEmailAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        await EnsureInitializedAsync();
        string key = email.Trim().ToLowerInvariant();

        if (_isMongoConnected && _usersCollection != null)
        {
            try
            {
                var user = await _usersCollection.Find(BuildEmailMatchFilter(key)).FirstOrDefaultAsync();
                if (user != null)
                {
                    _cachedUsers[key] = user;
                    return user;
                }
            }
            catch { }
        }

        _cachedUsers.TryGetValue(key, out var uCached);
        return uCached;
    }

    public async Task<SaveZonixUser> CreateOrUpdateUserAsync(SaveZonixUser user)
    {
        if (string.IsNullOrWhiteSpace(user.Email)) return user;
        string normalizedEmail = user.Email.Trim().ToLowerInvariant();
        user.Email = normalizedEmail;
        _cachedUsers[normalizedEmail] = user;

        if (_isMongoConnected && _usersCollection != null)
        {
            try
            {
                var filter = BuildEmailMatchFilter(normalizedEmail);
                var existing = await _usersCollection.Find(filter).FirstOrDefaultAsync();
                if (existing != null && !string.IsNullOrEmpty(existing.Id))
                {
                    user.Id = existing.Id;
                    // Targeted $set update preserves Node.js-specific fields (e.g. lowercase password, dailyDownloads)
                    var update = Builders<SaveZonixUser>.Update
                        .Set(u => u.FullName, user.FullName)
                        .Set(u => u.Email, normalizedEmail)
                        .Set(u => u.Role, user.Role)
                        .Set(u => u.PasswordHash, user.PasswordHash)
                        .Set(u => u.IsVip, user.IsVip)
                        .Set(u => u.VipPlan, user.VipPlan)
                        .Set(u => u.VipExpiresAt, user.VipExpiresAt)
                        .Set(u => u.IsActive, user.IsActive);

                    await _usersCollection.UpdateOneAsync(Builders<SaveZonixUser>.Filter.Eq(u => u.Id, existing.Id), update);
                }
                else
                {
                    await _usersCollection.InsertOneAsync(user);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Error saving user to MongoDB: {Message}", ex.Message);
            }
        }

        return user;
    }

    public async Task<List<SaveZonixUser>> GetAllUsersAsync(string? search = null)
    {
        await EnsureInitializedAsync();

        if (_isMongoConnected && _usersCollection != null)
        {
            try
            {
                var filter = Builders<SaveZonixUser>.Filter.Empty;
                if (!string.IsNullOrWhiteSpace(search))
                {
                    var rx = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
                    filter = Builders<SaveZonixUser>.Filter.Or(
                        Builders<SaveZonixUser>.Filter.Regex(u => u.FullName, rx),
                        Builders<SaveZonixUser>.Filter.Regex(u => u.Email, rx),
                        Builders<SaveZonixUser>.Filter.Regex("name", rx),
                        Builders<SaveZonixUser>.Filter.Regex("email", rx)
                    );
                }

                return await _usersCollection.Find(filter).SortByDescending(u => u.CreatedAt).ToListAsync();
            }
            catch { }
        }

        var users = _cachedUsers.Values.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLowerInvariant();
            users = users.Where(u => u.FullName.ToLowerInvariant().Contains(s) || u.Email.ToLowerInvariant().Contains(s));
        }
        return users.OrderByDescending(u => u.CreatedAt).ToList();
    }

    public async Task<bool> ToggleUserStatusAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var key = email.Trim().ToLowerInvariant();
        var user = await FindUserByEmailAsync(key);
        if (user != null)
        {
            user.IsActive = !user.IsActive;
            await CreateOrUpdateUserAsync(user);
            return true;
        }
        return false;
    }

    public async Task<bool> ChangeUserRoleAsync(string email, string newRole)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var key = email.Trim().ToLowerInvariant();
        var user = await FindUserByEmailAsync(key);
        if (user != null)
        {
            user.Role = newRole;
            await CreateOrUpdateUserAsync(user);
            return true;
        }
        return false;
    }

    public async Task<bool> DeleteUserAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var key = email.Trim().ToLowerInvariant();
        bool cachedRemoved = _cachedUsers.TryRemove(key, out _);

        if (_isMongoConnected && _usersCollection != null)
        {
            try
            {
                var res = await _usersCollection.DeleteOneAsync(BuildEmailMatchFilter(key));
                return res.DeletedCount > 0 || cachedRemoved;
            }
            catch { }
        }

        return cachedRemoved;
    }

    public async Task<bool> ClearLogsAsync()
    {
        lock (_cacheLock)
        {
            _cachedLogs.Clear();
        }
        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                await _downloadsCollection.DeleteManyAsync(_ => true);
                return true;
            }
            catch { }
        }
        return true;
    }

    public async Task<List<DownloadRecord>> GetUserDownloadHistoryAsync(string userId, int limit = 50)
    {
        if (_isMongoConnected && _downloadsCollection != null)
        {
            try
            {
                return await _downloadsCollection
                    .Find(x => x.UserId == userId)
                    .SortByDescending(x => x.CreatedAt)
                    .Limit(limit)
                    .ToListAsync();
            }
            catch { }
        }

        return _cachedLogs
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(limit)
            .ToList();
    }

    public async Task SeedInitialCollectionsAsync()
    {
        if (!_isMongoConnected || _database == null) return;

        try
        {
            // 1. Seed Site Rules / Engine Profiles
            if (_siteRulesCollection != null && await _siteRulesCollection.CountDocumentsAsync(_ => true) == 0)
            {
                var initialRules = new List<SiteRule>
                {
                    new SiteRule { Domain = "pornhub.com", DisplayName = "PornHub / PHN CDN", RuleType = "Strict", MaxThreads = 24, WafType = "Signed-Query Token", RequiresReferer = true },
                    new SiteRule { Domain = "xhamster.com", DisplayName = "xHamster Network", RuleType = "Strict", MaxThreads = 24, WafType = "Rate-Limited HLS", RequiresReferer = true },
                    new SiteRule { Domain = "spankbang.com", DisplayName = "SpankBang Tube", RuleType = "Strict", MaxThreads = 32, WafType = "Byte-Chunk Throttle", RequiresReferer = true },
                    new SiteRule { Domain = "okxxx.com", DisplayName = "OKXXX Video", RuleType = "Strict", MaxThreads = 32, WafType = "Direct Stream", RequiresReferer = true },
                    new SiteRule { Domain = "youtube.com", DisplayName = "YouTube / GoogleVideo", RuleType = "Open", MaxThreads = 256, WafType = "None (High Bandwidth)", RequiresReferer = false },
                    new SiteRule { Domain = "pixelflix.cc", DisplayName = "PixelFlix / Reels", RuleType = "Open", MaxThreads = 256, WafType = "Direct Stream", RequiresReferer = false },
                    new SiteRule { Domain = "vimeo.com", DisplayName = "Vimeo Video", RuleType = "Open", MaxThreads = 128, WafType = "None", RequiresReferer = false }
                };
                await _siteRulesCollection.InsertManyAsync(initialRules);
                Console.WriteLine("[MongoDB Seed] Seeded SaveZonixDb.site_rules");
            }

            // 2. Seed Platforms Info
            if (_platformsCollection != null && await _platformsCollection.CountDocumentsAsync(_ => true) == 0)
            {
                var initialPlatforms = new List<PlatformInfo>
                {
                    new PlatformInfo { Name = "Pornhub", SupportedProtocols = "HLS, DASH, MP4", MaxQuality = "1080p 60fps / 4K", Status = "Operational", Icon = "🔥" },
                    new PlatformInfo { Name = "YouTube", SupportedProtocols = "Muxed MP4, Adaptive HLS, M4A", MaxQuality = "4K / 1080p / 720p", Status = "Operational", Icon = "▶️" },
                    new PlatformInfo { Name = "xHamster", SupportedProtocols = "HLS Stream, Direct MP4", MaxQuality = "1080p / 720p", Status = "Operational", Icon = "⚡" },
                    new PlatformInfo { Name = "SpankBang", SupportedProtocols = "Direct 4K MP4, 1080p, 720p", MaxQuality = "4K Ultra HD", Status = "Operational", Icon = "💎" },
                    new PlatformInfo { Name = "OKXXX", SupportedProtocols = "HTML5 Video, MP4", MaxQuality = "1080p Full HD", Status = "Operational", Icon = "🚀" },
                    new PlatformInfo { Name = "PixelFlix", SupportedProtocols = "HLS Master, CDN Stream", MaxQuality = "1080p Full HD", Status = "Operational", Icon = "🎬" }
                };
                await _platformsCollection.InsertManyAsync(initialPlatforms);
                Console.WriteLine("[MongoDB Seed] Seeded SaveZonixDb.platforms");
            }

            // 3. Seed Security Audit Logs (avoid hardcoding personal email addresses)
            if (_securityLogsCollection != null && await _securityLogsCollection.CountDocumentsAsync(_ => true) == 0)
            {
                string adminEmail = _config["SeedAdminEmail"] ?? Environment.GetEnvironmentVariable("ADMIN_EMAIL") ?? "system@savezonix.local";
                var initialLogs = new List<SecurityLog>
                {
                    new SecurityLog { EventType = "SystemInit", UserEmail = adminEmail, IpAddress = "127.0.0.1", Details = "SaveZonix Engine Initialized", Status = "Success" },
                    new SecurityLog { EventType = "DatabaseReady", UserEmail = adminEmail, IpAddress = "127.0.0.1", Details = "MongoDB Cluster connected to SaveZonixDb", Status = "Success" }
                };
                await _securityLogsCollection.InsertManyAsync(initialLogs);
            }

            // 4. Seed Settings if empty
            if (_settingsCollection != null && await _settingsCollection.CountDocumentsAsync(_ => true) == 0)
            {
                string adminEmail = _config["SeedAdminEmail"] ?? Environment.GetEnvironmentVariable("ADMIN_EMAIL") ?? "";
                var initSettings = new PlatformSettings
                {
                    SiteName = "SaveZonix",
                    AllowGuestDownloads = true,
                    GuestDailyDownloadLimit = 10,
                    RequireEmailVerification = false,
                    AdminEmail = adminEmail,
                    UpdatedAt = DateTime.UtcNow
                };
                await _settingsCollection.InsertOneAsync(initSettings);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Seed collections notice: {Message}", ex.Message);
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int counter = 0;
        decimal number = bytes;
        while (Math.Round(number / 1024) >= 1)
        {
            number /= 1024;
            counter++;
        }
        return $"{number:n1} {suffixes[counter]}";
    }
}
