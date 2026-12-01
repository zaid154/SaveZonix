const express = require('express');
const mongoose = require('mongoose');
const AppConfig = require('../models/AppConfig');
const { publicCache, adminCache } = require('../utils/cache');
const { adminAuth } = require('../middleware/auth');
const { validateBody, appConfigUpdateSchema } = require('../middleware/validate');
const { isPrivateMode, getPaymentMode } = require('../config/env');

const router = express.Router();

const DEFAULT_CONFIG = {
  latestAppVersion: '2.6.1',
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

module.exports = router;
