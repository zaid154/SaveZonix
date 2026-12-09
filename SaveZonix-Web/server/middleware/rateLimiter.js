const { getClientIp } = require('../utils/sanitize');

let upstashRedis = null;

if (process.env.UPSTASH_REDIS_REST_URL && process.env.UPSTASH_REDIS_REST_TOKEN) {
  try {
    const { Redis } = require('@upstash/redis');
    upstashRedis = new Redis({
      url: process.env.UPSTASH_REDIS_REST_URL,
      token: process.env.UPSTASH_REDIS_REST_TOKEN
    });
    console.log('[RateLimiter] Upstash Redis connected for distributed rate limiting');
  } catch (err) {
    console.warn('[RateLimiter] Upstash Redis initialization warning:', err.message);
  }
}

const MAX_MEMORY_ENTRIES = 10000;
const memoryStore = new Map();

function touchMemoryEntry(key, record) {
  memoryStore.delete(key);
  memoryStore.set(key, record);
  while (memoryStore.size > MAX_MEMORY_ENTRIES) {
    const oldestKey = memoryStore.keys().next().value;
    if (oldestKey === undefined) break;
    memoryStore.delete(oldestKey);
  }
}

setInterval(() => {
  const now = Date.now();
  for (const [key, record] of memoryStore.entries()) {
    if (now > record.resetTime) {
      memoryStore.delete(key);
    }
  }
}, 5 * 60 * 1000).unref();

function createRateLimiter({
  windowMs = 60 * 1000,
  max = 30,
  message = 'Too many requests, please try again later.',
  keyGenerator = null
} = {}) {
  return async function rateLimiterMiddleware(req, res, next) {
    const ip = getClientIp(req);
    const routePattern = `${req.baseUrl || ''}${req.route?.path || req.path || ''}`.slice(0, 120);
    const key = typeof keyGenerator === 'function'
      ? `ratelimit:${routePattern}:${keyGenerator(req, ip)}`
      : `ratelimit:${routePattern}:${ip}`;

    if (upstashRedis) {
      try {
        const count = await upstashRedis.incr(key);
        if (count === 1) {
          await upstashRedis.expire(key, Math.ceil(windowMs / 1000));
        }

        res.setHeader('X-RateLimit-Limit', max);
        res.setHeader('X-RateLimit-Remaining', Math.max(0, max - count));

        if (count > max) {
          return res.status(429).json({
            success: false,
            code: 'RATE_LIMIT_EXCEEDED',
            message
          });
        }
        return next();
      } catch (redisErr) {
        console.warn('[RateLimiter] Redis error, falling back to memory:', redisErr.message);
      }
    }

    const now = Date.now();
    let record = memoryStore.get(key);

    if (!record || now > record.resetTime) {
      record = {
        count: 1,
        resetTime: now + windowMs
      };
    } else {
      record.count += 1;
    }
    touchMemoryEntry(key, record);

    res.setHeader('X-RateLimit-Limit', max);
    res.setHeader('X-RateLimit-Remaining', Math.max(0, max - record.count));
    res.setHeader('X-RateLimit-Reset', Math.ceil(record.resetTime / 1000));

    if (record.count > max) {
      return res.status(429).json({
        success: false,
        code: 'RATE_LIMIT_EXCEEDED',
        message
      });
    }

    next();
  };
}

const ADMIN_KEY_FAIL_WINDOW_MS = 15 * 60 * 1000;
const ADMIN_KEY_FAIL_MAX = 8;

async function checkRateLimitKey(key, windowMs, max) {
  if (upstashRedis) {
    try {
      const currentRaw = await upstashRedis.get(key);
      const current = Number(currentRaw || 0);
      return { blocked: current >= max, count: current };
    } catch {}
  }
  const now = Date.now();
  const record = memoryStore.get(key);
  if (!record || now > record.resetTime) {
    return { blocked: false, count: 0 };
  }
  return { blocked: record.count >= max, count: record.count };
}

async function incrementRateLimitKey(key, windowMs, max) {
  if (upstashRedis) {
    try {
      const count = await upstashRedis.incr(key);
      if (count === 1) {
        await upstashRedis.expire(key, Math.ceil(windowMs / 1000));
      }
      return { blocked: count > max, count };
    } catch {}
  }
  const now = Date.now();
  let record = memoryStore.get(key);
  if (!record || now > record.resetTime) {
    record = { count: 1, resetTime: now + windowMs };
  } else {
    record.count += 1;
  }
  touchMemoryEntry(key, record);
  return { blocked: record.count > max, count: record.count };
}

async function resetRateLimitKey(key) {
  memoryStore.delete(key);
  if (upstashRedis) {
    try { await upstashRedis.del(key); } catch {}
  }
}

async function isAdminKeyRateLimited(ip) {
  return checkRateLimitKey(`ratelimit:admin-key-fail:${ip}`, ADMIN_KEY_FAIL_WINDOW_MS, ADMIN_KEY_FAIL_MAX);
}

async function recordInvalidAdminKeyAttempt(ip) {
  return incrementRateLimitKey(`ratelimit:admin-key-fail:${ip}`, ADMIN_KEY_FAIL_WINDOW_MS, ADMIN_KEY_FAIL_MAX);
}

async function clearAdminKeyFailures(ip) {
  return resetRateLimitKey(`ratelimit:admin-key-fail:${ip}`);
}

/**
 * Uniform cooldown guard (e.g. 60s between OTP/reset emails) independent of account existence.
 */
async function checkAndTriggerCooldown(scopeKey, cooldownMs = 60000) {
  const key = `ratelimit:cooldown:${scopeKey}`;
  const now = Date.now();

  if (upstashRedis) {
    try {
      const ttlRemaining = await upstashRedis.pttl(key);
      if (ttlRemaining > 0) {
        return { active: true, remainingSec: Math.max(1, Math.ceil(ttlRemaining / 1000)) };
      }
      await upstashRedis.set(key, '1', { px: cooldownMs });
      return { active: false, remainingSec: 0 };
    } catch {}
  }

  const record = memoryStore.get(key);
  if (record && now < record.resetTime) {
    return { active: true, remainingSec: Math.max(1, Math.ceil((record.resetTime - now) / 1000)) };
  }
  touchMemoryEntry(key, { count: 1, resetTime: now + cooldownMs });
  return { active: false, remainingSec: 0 };
}

module.exports = {
  createRateLimiter,
  isAdminKeyRateLimited,
  recordInvalidAdminKeyAttempt,
  clearAdminKeyFailures,
  checkAndTriggerCooldown,
  authLimiter: createRateLimiter({
    windowMs: 15 * 60 * 1000,
    max: 10,
    message: 'Too many authentication attempts. Please try again after 15 minutes.'
  }),
  otpVerifyLimiter: createRateLimiter({
    windowMs: 15 * 60 * 1000,
    max: 12,
    message: 'Too many verification attempts. Please try again after 15 minutes.'
  }),
  adminLoginLimiter: createRateLimiter({
    windowMs: 15 * 60 * 1000,
    max: 8,
    message: 'Too many admin sign-in attempts. Please wait 15 minutes before retrying.'
  }),
  paymentLimiter: createRateLimiter({
    windowMs: 15 * 60 * 1000,
    max: 20,
    message: 'Too many payment requests. Please wait a few minutes and try again.'
  }),
  feedbackLimiter: createRateLimiter({
    windowMs: 15 * 60 * 1000,
    max: 10,
    message: 'Too many feedback submissions. Please try again later.'
  }),
  downloadApiLimiter: createRateLimiter({
    windowMs: 60 * 1000,
    max: 30,
    message: 'Too many download requests. Please pace your requests.'
  }),
  publicApiLimiter: createRateLimiter({
    windowMs: 60 * 1000,
    max: 180,
    message: 'Rate limit exceeded. Please slow down your requests.'
  })
};
