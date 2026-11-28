/**
 * ResilientCache: Bounded LRU cache with TTL Jitter, Request Coalescing (Singleflight),
 * Stale-While-Revalidate (Refresh-Ahead), Epoch-safe Invalidation, and Negative-Cache Protection.
 */
class ResilientCache {
  constructor({
    name = 'default',
    maxEntries = 500,
    defaultTtlMs = 60 * 1000,
    defaultStaleTtlMs = 0,
    jitterRatio = 0.15
  } = {}) {
    this.name = name;
    this.maxEntries = Math.max(1, maxEntries);
    this.defaultTtlMs = Math.max(100, defaultTtlMs);
    this.defaultStaleTtlMs = Math.max(0, defaultStaleTtlMs);
    this.jitterRatio = Math.min(0.5, Math.max(0, jitterRatio));

    this.entries = new Map();
    this.inFlight = new Map();
    this.swrInFlight = new Map();
    this.epoch = 0;

    this.metrics = {
      hits: 0,
      swrHits: 0,
      misses: 0,
      coalesced: 0,
      loads: 0,
      loadErrors: 0
    };
  }

  _applyJitter(ms) {
    if (!this.jitterRatio || ms <= 0) return ms;
    const spread = ms * this.jitterRatio;
    const offset = (Math.random() * 2 - 1) * spread;
    return Math.max(50, Math.round(ms + offset));
  }

  _touch(key, entry) {
    this.entries.delete(key);
    this.entries.set(key, entry);
  }

  _evictIfNeeded() {
    while (this.entries.size > this.maxEntries) {
      const oldestKey = this.entries.keys().next().value;
      if (oldestKey === undefined) break;
      this.entries.delete(oldestKey);
    }
  }

  get(key) {
    const entry = this.entries.get(key);
    if (!entry) return undefined;

    if (Date.now() >= entry.expiresAt) {
      this.entries.delete(key);
      return undefined;
    }

    this._touch(key, entry);
    return entry.value;
  }

  set(key, value, { ttlMs = this.defaultTtlMs, staleTtlMs = this.defaultStaleTtlMs } = {}) {
    const now = Date.now();
    const effectiveTtl = this._applyJitter(ttlMs);
    const hasStaleWindow = staleTtlMs > 0 && staleTtlMs < effectiveTtl;
    const staleAt = hasStaleWindow
      ? now + Math.max(25, this._applyJitter(staleTtlMs))
      : now + effectiveTtl;

    const entry = {
      value,
      createdAt: now,
      staleAt,
      expiresAt: now + effectiveTtl
    };

    this._touch(key, entry);
    this._evictIfNeeded();
    return entry;
  }

  _startLoad(key, loader, opts, flightMap) {
    const record = {
      epoch: this.epoch,
      stale: false,
      promise: null
    };

    const runPromise = (async () => {
      this.metrics.loads += 1;
      try {
        const value = await loader();
        const shouldCache = !(opts.skipCacheIf && opts.skipCacheIf(value));
        if (shouldCache && !record.stale && record.epoch === this.epoch) {
          this.set(key, value, opts);
        }
        return value;
      } catch (err) {
        this.metrics.loadErrors += 1;
        throw err;
      } finally {
        if (flightMap.get(key) === record) {
          flightMap.delete(key);
        }
      }
    })();

    record.promise = runPromise;
    flightMap.set(key, record);
    return record;
  }

  /**
   * Fetch cached value or coalesce concurrent misses into a single underlying loader invocation.
   * Supports Refresh-Ahead / Stale-While-Revalidate when staleTtlMs < ttlMs.
   */
  async getOrLoad(key, loader, opts = {}) {
    const now = Date.now();
    const entry = this.entries.get(key);

    if (entry && now < entry.expiresAt) {
      this._touch(key, entry);

      // Refresh-Ahead / SWR window
      if (now >= entry.staleAt) {
        this.metrics.swrHits += 1;
        if (!this.swrInFlight.has(key) && !this.inFlight.has(key)) {
          const bgRecord = this._startLoad(key, loader, opts, this.swrInFlight);
          bgRecord.promise.catch((err) => {
            console.warn(`[Cache:${this.name}] Background SWR refresh failed for "${key}":`, err?.message || err);
          });
        }
      } else {
        this.metrics.hits += 1;
      }
      return entry.value;
    }

    if (entry && now >= entry.expiresAt) {
      this.entries.delete(key);
    }

    const existingFlight = this.inFlight.get(key);
    if (existingFlight && !existingFlight.stale && existingFlight.epoch === this.epoch) {
      this.metrics.coalesced += 1;
      return existingFlight.promise;
    }

    this.metrics.misses += 1;
    const flightRecord = this._startLoad(key, loader, opts, this.inFlight);
    return flightRecord.promise;
  }

  invalidate(key) {
    this.entries.delete(key);
    const active = this.inFlight.get(key);
    if (active) {
      active.stale = true;
      this.inFlight.delete(key);
    }
    const bg = this.swrInFlight.get(key);
    if (bg) {
      bg.stale = true;
      this.swrInFlight.delete(key);
    }
  }

  invalidatePrefix(prefix) {
    if (!prefix) return;
    for (const k of Array.from(this.entries.keys())) {
      if (k.startsWith(prefix)) {
        this.entries.delete(k);
      }
    }
    for (const [k, rec] of Array.from(this.inFlight.entries())) {
      if (k.startsWith(prefix)) {
        rec.stale = true;
        this.inFlight.delete(k);
      }
    }
    for (const [k, rec] of Array.from(this.swrInFlight.entries())) {
      if (k.startsWith(prefix)) {
        rec.stale = true;
        this.swrInFlight.delete(k);
      }
    }
  }

  clear() {
    this.epoch += 1;
    this.entries.clear();
    for (const rec of this.inFlight.values()) {
      rec.stale = true;
    }
    for (const rec of this.swrInFlight.values()) {
      rec.stale = true;
    }
    this.inFlight.clear();
    this.swrInFlight.clear();
  }

  getStats() {
    return {
      name: this.name,
      size: this.entries.size,
      maxEntries: this.maxEntries,
      inFlight: this.inFlight.size,
      swrInFlight: this.swrInFlight.size,
      epoch: this.epoch,
      ...this.metrics
    };
  }
}

const publicCache = new ResilientCache({
  name: 'public',
  maxEntries: 500,
  defaultTtlMs: 60 * 1000,
  defaultStaleTtlMs: 45 * 1000,
  jitterRatio: 0.15
});

const adminCache = new ResilientCache({
  name: 'admin',
  maxEntries: 100,
  defaultTtlMs: 15 * 1000,
  defaultStaleTtlMs: 10 * 1000,
  jitterRatio: 0.15
});

module.exports = {
  ResilientCache,
  publicCache,
  adminCache
};
