using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace SaveZonix.Services;

public class RedisCacheService : IRedisCacheService
{
    private const int MaxMemoryFallbackEntries = 2000;
    private readonly IConnectionMultiplexer? _redis;
    private readonly IDatabase? _db;
    private readonly ILogger<RedisCacheService> _logger;
    private readonly ConcurrentDictionary<string, (string Json, DateTime Expiry)> _memoryFallback = new();
    private readonly ConcurrentDictionary<string, (long Value, DateTime Expiry)> _memoryCounters = new();
    private readonly SemaphoreSlim[] _stampedeLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public bool IsConnected => _redis != null && _redis.IsConnected;
    public string CacheProviderName => IsConnected ? "Redis v7.0 (StackExchange.Redis)" : "Memory-Cache Fallback";

    public RedisCacheService(IConfiguration config, ILogger<RedisCacheService> logger, IConnectionMultiplexer? redis = null)
    {
        _logger = logger;
        _redis = redis;

        if (_redis != null)
        {
            try
            {
                _db = _redis.GetDatabase();
                _logger.LogInformation("[Redis Cache] Successfully connected to Redis distributed cache.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache Warning] Failed to initialize Redis database context: {Message}. Active in In-Memory Fallback mode.", ex.Message);
            }
        }
        else
        {
            _logger.LogInformation("[Redis Cache] Redis connection not configured. Running in Memory Fallback mode.");
        }
    }

    private async Task<(bool Found, T? Value)> TryGetInternalAsync<T>(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return (false, default);

        if (IsConnected && _db != null)
        {
            try
            {
                var val = await _db.StringGetAsync(key);
                if (val.HasValue)
                {
                    return (true, JsonSerializer.Deserialize<T>(val.ToString(), _jsonOptions));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache] GetAsync error for key {Key}: {Message}. Checking memory fallback.", key, ex.Message);
            }
        }

        if (_memoryFallback.TryGetValue(key, out var item))
        {
            if (DateTime.UtcNow <= item.Expiry)
            {
                try
                {
                    return (true, JsonSerializer.Deserialize<T>(item.Json, _jsonOptions));
                }
                catch
                {
                    _memoryFallback.TryRemove(key, out _);
                }
            }
            else
            {
                _memoryFallback.TryRemove(key, out _);
            }
        }

        if (_memoryCounters.TryGetValue(key, out var counter))
        {
            if (DateTime.UtcNow <= counter.Expiry)
            {
                try
                {
                    var underlying = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                    if (underlying == typeof(long)) return (true, (T)(object)counter.Value);
                    if (underlying == typeof(int)) return (true, (T)(object)checked((int)counter.Value));
                    if (underlying == typeof(string)) return (true, (T)(object)counter.Value.ToString());
                    return (true, JsonSerializer.Deserialize<T>(counter.Value.ToString(), _jsonOptions));
                }
                catch { }
            }
            else
            {
                _memoryCounters.TryRemove(key, out _);
            }
        }

        return (false, default);
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        var (_, val) = await TryGetInternalAsync<T>(key);
        return val;
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan? expiry = null)
    {
        if (string.IsNullOrWhiteSpace(key) || value == null) return;

        var exp = expiry ?? TimeSpan.FromHours(6);
        string json = JsonSerializer.Serialize(value, _jsonOptions);

        if (IsConnected && _db != null)
        {
            try
            {
                await _db.StringSetAsync(key, json, exp);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache] SetAsync error for key {Key}: {Message}. Storing in memory fallback.", key, ex.Message);
            }
        }

        SweepMemoryCacheIfNeeded();
        _memoryFallback[key] = (json, DateTime.UtcNow.Add(exp));
    }

    public async Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiry = null)
    {
        var (found, cached) = await TryGetInternalAsync<T>(key);
        if (found) return cached!;

        var gate = _stampedeLocks[(key.GetHashCode() & 0x7FFFFFFF) % _stampedeLocks.Length];
        await gate.WaitAsync();
        try
        {
            (found, cached) = await TryGetInternalAsync<T>(key);
            if (found) return cached!;

            var fresh = await factory();
            if (fresh != null)
            {
                await SetAsync(key, fresh, expiry);
            }
            return fresh;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> RemoveAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        bool removed = false;
        if (IsConnected && _db != null)
        {
            try
            {
                removed = await _db.KeyDeleteAsync(key);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache] RemoveAsync error: {Message}", ex.Message);
            }
        }

        bool fallbackRemoved = _memoryFallback.TryRemove(key, out _);
        fallbackRemoved |= _memoryCounters.TryRemove(key, out _);
        return removed || fallbackRemoved;
    }

    public async Task RemoveByPrefixAsync(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return;

        if (IsConnected && _redis != null && _db != null)
        {
            try
            {
                var endpoints = _redis.GetEndPoints();
                foreach (var endpoint in endpoints)
                {
                    var server = _redis.GetServer(endpoint);
                    if (!server.IsConnected) continue;

                    var batch = new List<RedisKey>(250);
                    await foreach (var key in server.KeysAsync(pattern: prefix + "*", pageSize: 250))
                    {
                        batch.Add(key);
                        if (batch.Count >= 250)
                        {
                            await _db.KeyDeleteAsync(batch.ToArray());
                            batch.Clear();
                        }
                    }
                    if (batch.Count > 0)
                    {
                        await _db.KeyDeleteAsync(batch.ToArray());
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache] RemoveByPrefixAsync error: {Message}", ex.Message);
            }
        }

        foreach (var k in _memoryFallback.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _memoryFallback.TryRemove(k, out _);
        }
        foreach (var k in _memoryCounters.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _memoryCounters.TryRemove(k, out _);
        }
    }

    public async Task<long> IncrementAsync(string key, long value = 1, TimeSpan? expiry = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return 0;

        if (IsConnected && _db != null)
        {
            try
            {
                long result = await _db.StringIncrementAsync(key, value);
                if (expiry.HasValue)
                {
                    await _db.KeyExpireAsync(key, expiry.Value);
                }
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Redis Cache] IncrementAsync error: {Message}", ex.Message);
            }
        }

        var now = DateTime.UtcNow;
        var expTime = now.Add(expiry ?? TimeSpan.FromHours(6));
        var updated = _memoryCounters.AddOrUpdate(
            key,
            _ => (value, expTime),
            (_, old) => old.Expiry <= now ? (value, expTime) : (old.Value + value, expiry.HasValue ? expTime : old.Expiry));
        return updated.Value;
    }

    public async Task ClearAllAsync()
    {
        await RemoveByPrefixAsync("savezonix:");
        _memoryFallback.Clear();
        _memoryCounters.Clear();
    }

    private void SweepMemoryCacheIfNeeded()
    {
        var now = DateTime.UtcNow;
        if (_memoryFallback.Count > MaxMemoryFallbackEntries)
        {
            foreach (var kv in _memoryFallback)
            {
                if (kv.Value.Expiry <= now) _memoryFallback.TryRemove(kv.Key, out _);
            }
            if (_memoryFallback.Count > MaxMemoryFallbackEntries)
            {
                foreach (var kv in _memoryFallback.OrderBy(k => k.Value.Expiry).Take(_memoryFallback.Count - MaxMemoryFallbackEntries))
                {
                    _memoryFallback.TryRemove(kv.Key, out _);
                }
            }
        }

        if (_memoryCounters.Count > MaxMemoryFallbackEntries)
        {
            foreach (var kv in _memoryCounters)
            {
                if (kv.Value.Expiry <= now) _memoryCounters.TryRemove(kv.Key, out _);
            }
        }
    }
}
