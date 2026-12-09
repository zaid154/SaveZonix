const mongoose = require('mongoose');
const User = require('../models/User');
const Plan = require('../models/Plan');
const AppConfig = require('../models/AppConfig');
const UsageLog = require('../models/UsageLog');
const { checkUserSubscription } = require('../services/subscriptionService');
const { publicCache } = require('../utils/cache');
const { isPrivateMode } = require('../config/env');
const { hashIpAddress } = require('../utils/sanitize');
const {
  getClientIp,
  getUserRole,
  extractBearerOrCookieToken,
  resolveVerifiedUserFromToken
} = require('./auth');

const MAX_SLOT_ENTRIES = 10000;
const SLOT_TTL_MS = 120 * 1000;
const activeDownloadSlots = new Map();

function pruneStaleSlots(now = Date.now()) {
  for (const [k, rec] of activeDownloadSlots.entries()) {
    if (!rec || rec.count <= 0 || (now - rec.updatedAt) > SLOT_TTL_MS) {
      activeDownloadSlots.delete(k);
    }
  }
}

function getActiveSlotCount(quotaKey) {
  const now = Date.now();
  const rec = activeDownloadSlots.get(quotaKey);
  if (!rec || (now - rec.updatedAt) > SLOT_TTL_MS) {
    activeDownloadSlots.delete(quotaKey);
    return 0;
  }
  return Math.max(0, rec.count);
}

function acquireSlot(quotaKey) {
  const now = Date.now();
  const current = getActiveSlotCount(quotaKey);
  activeDownloadSlots.delete(quotaKey);
  activeDownloadSlots.set(quotaKey, { count: current + 1, updatedAt: now });
  while (activeDownloadSlots.size > MAX_SLOT_ENTRIES) {
    const oldestKey = activeDownloadSlots.keys().next().value;
    if (oldestKey === undefined) break;
    activeDownloadSlots.delete(oldestKey);
  }
}

function releaseSlot(quotaKey) {
  const rec = activeDownloadSlots.get(quotaKey);
  if (!rec) return;
  if (rec.count <= 1) {
    activeDownloadSlots.delete(quotaKey);
  } else {
    rec.count -= 1;
    rec.updatedAt = Date.now();
  }
}

setInterval(() => pruneStaleSlots(), 5 * 60 * 1000).unref();

const QUALITY_RANKS = {
  '360p': 1,
  '480p': 2,
  '720p': 3,
  '1080p': 4,
  '1440p': 5,
  '2k': 5,
  '2K': 5,
  '2160p': 6,
  '4k': 6,
  '4K': 6,
  '4320p': 7,
  '8k': 7,
  '8K': 7
};

const DEFAULT_PUBLIC_CONFIG = {
  guestDailyLimit: 3,
  guestMaxQuality: '720p',
  freeDailyLimit: 3,
  freeMaxQuality: '720p',
  onQualityExceeded: 'popup',
  maintenanceMode: false
};

/**
 * Calculates start of day (00:00:00) in Indian Standard Time (IST, UTC+5:30)
 */
function getMidnightIST() {
  const now = new Date();
  const istOffsetMs = 330 * 60 * 1000;
  const istTime = new Date(now.getTime() + istOffsetMs);
  istTime.setUTCHours(0, 0, 0, 0);
  return new Date(istTime.getTime() - istOffsetMs);
}

function getNextMidnightIST() {
  const midnight = getMidnightIST();
  return new Date(midnight.getTime() + 24 * 60 * 60 * 1000);
}

async function getCachedAppConfig() {
  if (mongoose.connection.readyState !== 1) {
    return DEFAULT_PUBLIC_CONFIG;
  }
  return publicCache.getOrLoad(
    'config:public',
    async () => {
      const doc = await AppConfig.findOne().lean();
      return doc || null;
    },
    { ttlMs: 60 * 1000, staleTtlMs: 45 * 1000, skipCacheIf: (v) => !v }
  ) || DEFAULT_PUBLIC_CONFIG;
}

async function getCachedPlan({ planId, planSlug }) {
  if (mongoose.connection.readyState !== 1) {
    return null;
  }
  if (planId) {
    const byId = await publicCache.getOrLoad(
      `plan:id:${String(planId)}`,
      async () => Plan.findById(planId).lean(),
      { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
    );
    if (byId) return byId;
  }
  const slug = String(planSlug || 'free').toLowerCase();
  return publicCache.getOrLoad(
    `plan:slug:${slug}`,
    async () => Plan.findOne({ slug }).lean(),
    { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
  );
}

/**
 * Core Server-Side Usage Enforcement Gatekeeper Middleware
 */
async function enforceDownloadLimits(req, res, next) {
  try {
    const ip = getClientIp(req);
    const fingerprint = String(req.headers['x-guest-fingerprint'] || req.query.fingerprint || '').trim().slice(0, 128);

    // 1. Identify User via verified JWT or auth cookie
    let user = null;
    const token = extractBearerOrCookieToken(req);

    if (token) {
      try {
        const authResult = await resolveVerifiedUserFromToken(token);
        if (authResult.error) {
          if (authResult.code === 'ACCOUNT_BANNED' || authResult.code === 'ACCOUNT_SUSPENDED') {
            return res.status(403).json({
              success: false,
              code: authResult.code,
              message: authResult.error
            });
          }
        } else if (authResult.user) {
          user = authResult.user;
          await checkUserSubscription(user);
        }
      } catch {
        // Token invalid or expired -> continue as guest
      }
    }

    // 2. Enforce Private Mode (disable guest downloads when PRIVATE_MODE=true)
    if (isPrivateMode() && !user) {
      return res.status(403).json({
        success: false,
        code: 'PRIVATE_MODE',
        message: 'This is a private project. Please sign in.'
      });
    }

    // 3. Load Cached Global Config (Singleflight + SWR)
    const config = await getCachedAppConfig();

    const isAdmin = Boolean(user && getUserRole(user) === 'admin');

    if (config.maintenanceMode && !isAdmin) {
      return res.status(503).json({
        success: false,
        code: 'MAINTENANCE_MODE',
        message: 'SaveZonix is currently undergoing scheduled maintenance. Please check back shortly.'
      });
    }

    if (user && user.isBanned) {
      return res.status(403).json({
        success: false,
        code: 'ACCOUNT_BANNED',
        message: user.bannedReason || 'Your account has been suspended for terms violation.'
      });
    }

    // 3. Resolve Limits & Quota
    let dailyLimit = 3;
    let monthlyLimit = -1;
    let maxConcurrent = 1;
    let maxVideoQuality = '720p';
    let maxAudioQuality = 128;
    let playlistAllowed = false;
    let planName = 'Guest';
    let planSlug = 'guest';

    if (isAdmin) {
      dailyLimit = -1;
      monthlyLimit = -1;
      maxConcurrent = 20;
      maxVideoQuality = '4K';
      maxAudioQuality = 320;
      playlistAllowed = true;
      planName = 'Admin';
      planSlug = 'admin';
    } else if (user) {
      const plan = await getCachedPlan({ planId: user.planId, planSlug: user.planSlug || 'free' });

      planName = plan?.name || 'Free';
      planSlug = plan?.slug || 'free';

      const rawFreeLimit = (plan?.dailyDownloadLimit === 5 || plan?.dailyDownloadLimit === 10)
        ? 3
        : (plan?.dailyDownloadLimit ?? config.freeDailyLimit ?? 3);
      dailyLimit = user.customDailyLimit !== null && user.customDailyLimit !== undefined
        ? user.customDailyLimit
        : rawFreeLimit;
      monthlyLimit = Number(plan?.monthlyDownloadLimit ?? -1);
      maxConcurrent = Math.max(1, Number(plan?.concurrentDownloads || 1));

      maxVideoQuality = user.customMaxQuality || plan?.maxVideoQuality || config.freeMaxQuality || '720p';
      maxAudioQuality = plan?.maxAudioQuality || 128;
      playlistAllowed = Boolean(plan?.playlistDownload);
    } else {
      const rawGuest = config.guestDailyLimit || config.guestDailyDownloadLimit;
      dailyLimit = (rawGuest === 2 || rawGuest === 10 || !rawGuest) ? 3 : rawGuest;
      maxConcurrent = 1;
      maxVideoQuality = config.guestMaxQuality || config.freeMaxQuality || '720p';
      maxAudioQuality = 128;
      playlistAllowed = false;
      planName = 'Guest';
      planSlug = 'guest';
    }

    // 4. Calculate Downloads Used Today since Midnight IST (and reserve active concurrency slot)
    const ipHash = hashIpAddress(ip);
    const quotaKey = user ? `user:${String(user._id)}` : `guest:${ipHash}`;
    const inFlightCount = getActiveSlotCount(quotaKey);

    if (inFlightCount >= maxConcurrent) {
      return res.status(429).json({
        success: false,
        code: 'CONCURRENT_LIMIT_REACHED',
        message: `Too many concurrent downloads in progress (max ${maxConcurrent} allowed on your plan). Please wait for active tasks to finish.`
      });
    }

    const midnightIST = getMidnightIST();
    const usageQuery = {
      status: 'completed',
      timestamp: { $gte: midnightIST }
    };

    if (user) {
      usageQuery.userId = user._id;
    } else if (fingerprint) {
      usageQuery.$or = [
        { guestFingerprint: fingerprint },
        { ipAddress: ipHash }
      ];
    } else {
      usageQuery.ipAddress = ipHash;
    }

    const isDesktopOffline = process.env.DESKTOP_LOCAL === 'true' && mongoose.connection.readyState !== 1;
    if (mongoose.connection.readyState !== 1 && !isDesktopOffline) {
      return res.status(503).json({
        success: false,
        code: 'DATABASE_UNAVAILABLE',
        message: 'Download quota service temporarily unavailable.'
      });
    }

    const usedTodayPromise = isDesktopOffline ? Promise.resolve(0) : UsageLog.countDocuments(usageQuery);
    const monthStart = new Date(Date.UTC(midnightIST.getUTCFullYear(), midnightIST.getUTCMonth(), 1));
    const usedMonthPromise = (!isDesktopOffline && user && !isAdmin && monthlyLimit > 0)
      ? UsageLog.countDocuments({ userId: user._id, status: 'completed', timestamp: { $gte: monthStart } })
      : Promise.resolve(0);

    if (isDesktopOffline) {
      dailyLimit = -1;
      maxVideoQuality = '4K';
      maxAudioQuality = 320;
      playlistAllowed = true;
      planName = 'Desktop Local';
      planSlug = 'desktop';
    }

    const [usedToday, usedThisMonth] = await Promise.all([usedTodayPromise, usedMonthPromise]);
    const effectiveDailyUsed = usedToday + inFlightCount;
    const remainingToday = dailyLimit === -1 ? 999999 : Math.max(0, dailyLimit - usedToday);

    // 5. Enforce Daily & Monthly Limits (accounting for active concurrent slots to block quota race bursts)
    if (dailyLimit !== -1 && effectiveDailyUsed >= dailyLimit) {
      return res.status(403).json({
        success: false,
        code: 'LIMIT_REACHED',
        message: user
          ? `You have reached your daily limit of ${dailyLimit} downloads. Upgrade plan for higher daily limits.`
          : `You have reached the guest limit of ${dailyLimit} downloads today. Please Sign In to continue.`,
        dailyLimit,
        usedToday,
        remainingToday: 0,
        planName,
        resetsAt: getNextMidnightIST()
      });
    }

    if (user && !isAdmin && monthlyLimit > 0 && (usedThisMonth + inFlightCount) >= monthlyLimit) {
      return res.status(403).json({
        success: false,
        code: 'MONTHLY_LIMIT_REACHED',
        message: `You have reached your monthly plan allowance of ${monthlyLimit} downloads.`,
        monthlyLimit,
        usedThisMonth,
        planName
      });
    }

    acquireSlot(quotaKey);
    let slotReleased = false;
    const safeReleaseSlot = () => {
      if (slotReleased) return;
      slotReleased = true;
      releaseSlot(quotaKey);
    };
    res.on('finish', safeReleaseSlot);
    res.on('close', safeReleaseSlot);

    // 6. Enforce Video Quality Ceiling
    const requestedQuality = (req.body?.quality || req.query?.quality || '720p').toString().toLowerCase();
    const reqRank = QUALITY_RANKS[requestedQuality] || QUALITY_RANKS['720p'];
    const maxRank = QUALITY_RANKS[maxVideoQuality.toLowerCase()] || QUALITY_RANKS['720p'];

    if (reqRank > maxRank) {
      if (config.onQualityExceeded === 'downgrade') {
        if (req.body && typeof req.body === 'object') {
          req.body.quality = maxVideoQuality;
        }
        req.qualityDowngraded = true;
      } else {
        return res.status(403).json({
          success: false,
          code: 'QUALITY_NOT_ALLOWED',
          message: `${requestedQuality.toUpperCase()} video quality is exclusive to higher plans. Your current plan allows up to ${maxVideoQuality}.`,
          requestedQuality,
          maxAllowedQuality: maxVideoQuality,
          planName
        });
      }
    }

    req.authMeta = {
      user,
      isGuest: !user,
      planName,
      planSlug,
      dailyLimit,
      usedToday,
      remainingToday,
      maxVideoQuality,
      maxAudioQuality,
      playlistAllowed,
      ipHash,
      fingerprint,
      resetsAt: getNextMidnightIST()
    };

    next();
  } catch (err) {
    console.error('[EnforceDownloadLimits] Error:', err);
    next(err);
  }
}

async function recordUsageLog(authMeta, downloadDetails) {
  try {
    if (mongoose.connection.readyState !== 1) {
      return null;
    }
    const doc = new UsageLog({
      userId: authMeta?.user?._id || null,
      guestFingerprint: authMeta?.fingerprint || null,
      ipAddress: authMeta?.ipHash || hashIpAddress(authMeta?.ip || '127.0.0.1'),
      platform: downloadDetails.platform || 'YouTube',
      quality: downloadDetails.quality || authMeta?.maxVideoQuality || '720p',
      format: downloadDetails.format || 'mp4',
      fileSizeBytes: downloadDetails.fileSizeBytes || 0,
      status: downloadDetails.status || 'completed'
    });
    await doc.save();
    return doc;
  } catch (err) {
    console.warn('[UsageLog] Failed to record download usage:', err.message);
    return null;
  }
}

module.exports = {
  enforceDownloadLimits,
  recordUsageLog,
  getMidnightIST,
  getNextMidnightIST
};
