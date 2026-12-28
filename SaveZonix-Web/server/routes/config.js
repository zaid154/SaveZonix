const express = require('express');
const crypto = require('crypto');
const mongoose = require('mongoose');
const AppConfig = require('../models/AppConfig');
const { publicCache, adminCache } = require('../utils/cache');
const { adminAuth } = require('../middleware/auth');
const { validateBody, appConfigUpdateSchema } = require('../middleware/validate');
const { isPrivateMode, getPaymentMode } = require('../config/env');

const router = express.Router();

const DEFAULT_CONFIG = {
  latestAppVersion: '2.5.4',
  minAllowedVersion: '2.0.0',
  forceUpdate: false,
  gracePeriodDays: 7,
  freeDailyLimit: 3,
  guestDailyLimit: 3,
  guestMaxQuality: '720p',
  freeMaxQuality: '720p',
  lock4KForVip: true,
  vipMonthlyPriceINR: 99,
  vipAnnualPriceINR: 799,
  vipLifetimePriceINR: 1999,
  chromeWebStoreUrl: '',
  silentAutoUpdate: true,
  announcementMessage: '',
  defaultThreads: 64,
  DefaultThreads: 64,
  maxThreads: 256,
  MaxThreads: 256,
  strictCdnMaxThreads: 32,
  StrictCdnMaxThreads: 32,
  openCdnMaxThreads: 128,
  registrationEnabled: true,
  RegistrationEnabled: true,
  maintenanceMode: false,
  MaintenanceMode: false
};

// GET /api/app-config - Cached public endpoint (Singleflight + SWR + jittered TTL)
router.get('/', async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      return res.json({
        success: true,
        privateMode: isPrivateMode(),
        isDesktopLocal: process.env.DESKTOP_LOCAL === 'true',
        paymentMode: getPaymentMode(),
        ...DEFAULT_CONFIG,
        offlineFallback: true
      });
    }
    const config = await publicCache.getOrLoad(
      'config:public',
      async () => {
        let doc = await AppConfig.findOne().lean();
        if (!doc) {
          const created = await AppConfig.create(DEFAULT_CONFIG);
          doc = created.toObject ? created.toObject() : created;
        }
        return doc;
      },
      { ttlMs: 60 * 1000, staleTtlMs: 45 * 1000, skipCacheIf: (v) => !v }
    );

    const defaultThreads = Number(config.DefaultThreads || config.defaultThreads || 64);
    const maxThreads = Number(config.MaxThreads || config.maxThreads || config.openCdnMaxThreads || 256);
    const strictCdnMaxThreads = Number(config.StrictCdnMaxThreads || config.strictCdnMaxThreads || 32);
    const registrationEnabled = config.RegistrationEnabled !== undefined
      ? !!config.RegistrationEnabled
      : (config.registrationEnabled !== undefined ? !!config.registrationEnabled : true);
    const maintenanceMode = !!(config.MaintenanceMode ?? config.maintenanceMode);

    return res.json({
      success: true,
      privateMode: isPrivateMode(),
      isDesktopLocal: process.env.DESKTOP_LOCAL === 'true',
      paymentMode: getPaymentMode(config.razorpayKeyId || process.env.RAZORPAY_KEY_ID || ''),
      latestAppVersion: config.latestAppVersion,
      minAllowedVersion: config.minAllowedVersion,
      forceUpdate: config.forceUpdate,
      gracePeriodDays: config.gracePeriodDays,
      freeDailyLimit: (config.freeDailyLimit === 5 || config.freeDailyLimit === 10 || !config.freeDailyLimit) ? 3 : config.freeDailyLimit,
      guestDailyLimit: (config.guestDailyLimit === 2 || config.guestDailyLimit === 10 || !config.guestDailyLimit) ? 3 : config.guestDailyLimit,
      guestMaxQuality: config.guestMaxQuality || '720p',
      freeMaxQuality: config.freeMaxQuality || '720p',
      lock4KForVip: config.lock4KForVip,
      vipMonthlyPriceINR: config.vipMonthlyPriceINR || DEFAULT_CONFIG.vipMonthlyPriceINR,
      vipAnnualPriceINR: config.vipAnnualPriceINR || DEFAULT_CONFIG.vipAnnualPriceINR,
      vipLifetimePriceINR: config.vipLifetimePriceINR || DEFAULT_CONFIG.vipLifetimePriceINR,
      chromeWebStoreUrl: '',
      appDownloadUrl: config.appDownloadUrl,
      appSha256: config.appSha256 || '',
      extensionVersion: config.extensionVersion || '2.5.4',
      extensionDownloadUrl: config.extensionDownloadUrl || 'https://savezonix-pro.vercel.app/SaveZonix-Extension.zip',
      extensionSha256: config.extensionSha256 || '',
      silentAutoUpdate: config.silentAutoUpdate !== false,
      announcementMessage: config.announcementMessage,
      maintenanceMode,
      MaintenanceMode: maintenanceMode,
      maintenanceDurationMinutes: config.maintenanceDurationMinutes || 15,
      maintenanceEndsAt: config.maintenanceEndsAt || null,
      maintenanceMessage: config.maintenanceMessage || 'Server routine upgrade in progress. All stream engines will resume shortly.',
      freeMaxSpeedMBps: config.freeMaxSpeedMBps ?? 15,
      vipMaxSpeedMBps: config.vipMaxSpeedMBps ?? 0,
      defaultThreads,
      DefaultThreads: defaultThreads,
      maxThreads,
      MaxThreads: maxThreads,
      strictCdnMaxThreads,
      StrictCdnMaxThreads: strictCdnMaxThreads,
      openCdnMaxThreads: config.openCdnMaxThreads || 128,
      registrationEnabled,
      RegistrationEnabled: registrationEnabled,
      platformThreadCaps: config.platformThreadCaps || { youtube: 64, instagram: 24, tiktok: 24, directCdn: 128 }
    });
  } catch {
    return res.json({
      success: true,
      privateMode: isPrivateMode(),
      isDesktopLocal: process.env.DESKTOP_LOCAL === 'true',
      paymentMode: getPaymentMode(),
      ...DEFAULT_CONFIG,
      offlineFallback: true
    });
  }
});

// POST /api/app-config/update - Admin authenticated & validated config update
router.post('/update', adminAuth, validateBody(appConfigUpdateSchema), async (req, res) => {
  try {
    let config = await AppConfig.findOne();
    if (!config) {
      config = new AppConfig(req.body);
    } else {
      Object.assign(config, req.body);
      config.updatedAt = new Date();
    }

    await config.save();
    publicCache.invalidate('config:public');
    publicCache.invalidate('extension:updates');
    adminCache.invalidate('admin:settings');

    const safeObj = config.toObject ? config.toObject() : { ...config };
    delete safeObj.youtubeCookie;
    delete safeObj.razorpayKeySecret;
    delete safeObj.stripeSecretKey;
    delete safeObj.turnstileSecretKey;

    return res.json({ success: true, message: 'Configuration updated successfully', config: safeObj });
  } catch (err) {
    return res.status(500).json({ success: false, error: 'Failed to update configuration' });
  }
});

// POST /api/app-config/sync-release - CI/CD release sync authenticated via RELEASE_SYNC_TOKEN
router.post('/sync-release', async (req, res) => {
  try {
    const expectedToken = String(process.env.RELEASE_SYNC_TOKEN || '').trim();
    const providedToken = String(req.headers['x-release-sync-token'] || '').trim();

    if (!expectedToken || !providedToken || expectedToken.length !== providedToken.length ||
        !crypto.timingSafeEqual(Buffer.from(expectedToken, 'utf8'), Buffer.from(providedToken, 'utf8'))) {
      return res.status(401).json({ success: false, error: 'Unauthorized release sync token' });
    }

    const {
      latestAppVersion,
      appDownloadUrl,
      appSha256,
      extensionVersion,
      extensionDownloadUrl,
      extensionSha256,
      updateChangelog
    } = req.body || {};

    const semverRe = /^\d+\.\d+\.\d+$/;
    const shaRe = /^[a-fA-F0-9]{64}$/;
    const patch = { updatedAt: new Date() };

    if (latestAppVersion) {
      if (!semverRe.test(String(latestAppVersion).trim())) {
        return res.status(400).json({ success: false, error: 'Invalid latestAppVersion' });
      }
      patch.latestAppVersion = String(latestAppVersion).trim();
    }
    if (appDownloadUrl) {
      const u = String(appDownloadUrl).trim();
      if (!u.startsWith('https://github.com/zaid154/SaveZonix/releases/download/')) {
        return res.status(400).json({ success: false, error: 'Invalid appDownloadUrl origin' });
      }
      patch.appDownloadUrl = u;
    }
    if (appSha256) {
      if (!shaRe.test(String(appSha256).trim())) {
        return res.status(400).json({ success: false, error: 'Invalid appSha256' });
      }
      patch.appSha256 = String(appSha256).trim().toLowerCase();
    }
    if (extensionVersion) {
      if (!semverRe.test(String(extensionVersion).trim())) {
        return res.status(400).json({ success: false, error: 'Invalid extensionVersion' });
      }
      patch.extensionVersion = String(extensionVersion).trim();
    }
    if (extensionDownloadUrl) {
      const eu = String(extensionDownloadUrl).trim();
      if (!eu.startsWith('https://github.com/zaid154/SaveZonix/releases/download/') &&
          !eu.startsWith('https://savezonix-pro.vercel.app/')) {
        return res.status(400).json({ success: false, error: 'Invalid extensionDownloadUrl origin' });
      }
      patch.extensionDownloadUrl = eu;
    }
    if (extensionSha256) {
      if (!shaRe.test(String(extensionSha256).trim())) {
        return res.status(400).json({ success: false, error: 'Invalid extensionSha256' });
      }
      patch.extensionSha256 = String(extensionSha256).trim().toLowerCase();
    }
    if (typeof updateChangelog === 'string' && updateChangelog.trim()) {
      patch.updateChangelog = updateChangelog.trim().slice(0, 500);
    }

    let config = await AppConfig.findOne();
    if (!config) {
      config = new AppConfig(patch);
    } else {
      Object.assign(config, patch);
    }
    await config.save();

    publicCache.invalidate('config:public');
    publicCache.invalidate('extension:updates');
    adminCache.invalidate('admin:settings');

    return res.json({
      success: true,
      latestAppVersion: config.latestAppVersion,
      extensionVersion: config.extensionVersion
    });
  } catch (err) {
    return res.status(500).json({ success: false, error: 'Failed to sync release metadata' });
  }
});

module.exports = router;
