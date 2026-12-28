const mongoose = require('mongoose');

const AppConfigSchema = new mongoose.Schema({
  // App Version & Auto-Update Controls
  latestAppVersion: {
    type: String,
    default: '2.5.4'
  },
  minAllowedVersion: {
    type: String,
    default: '2.0.0'
  },
  forceUpdate: {
    type: Boolean,
    default: false
  },
  gracePeriodDays: {
    type: Number,
    default: 7
  },
  appDownloadUrl: {
    type: String,
    default: 'https://github.com/zaid154/SaveZonix/releases/latest'
  },
  appSha256: {
    type: String,
    default: ''
  },
  updateChangelog: {
    type: String,
    default: 'High-speed multi-threaded engine, 4K Cinema Player & HLS stream capture.'
  },
  silentAutoUpdate: {
    type: Boolean,
    default: true
  },
  extensionVersion: {
    type: String,
    default: '2.5.4'
  },
  extensionDownloadUrl: {
    type: String,
    default: 'https://savezonix-pro.vercel.app/SaveZonix-Extension.zip'
  },
  extensionSha256: {
    type: String,
    default: ''
  },
  chromeWebStoreUrl: {
    type: String,
    default: ''
  },

  // Global Guest & Free Limits
  guestDailyLimit: {
    type: Number,
    default: 3
  },
  guestMaxQuality: {
    type: String,
    default: '720p'
  },
  freeDailyLimit: {
    type: Number,
    default: 3
  },
  freeMaxQuality: {
    type: String,
    default: '720p'
  },
  onQualityExceeded: {
    type: String,
    enum: ['popup', 'downgrade'],
    default: 'popup'
  },

  // Platform & Feature Toggles
  maintenanceMode: {
    type: Boolean,
    default: false
  },
  MaintenanceMode: {
    type: Boolean,
    default: false
  },
  maintenanceDurationMinutes: {
    type: Number,
    default: 15
  },
  maintenanceEndsAt: {
    type: Date,
    default: null
  },
  maintenanceMessage: {
    type: String,
    default: ''
  },
  allowSignups: {
    type: Boolean,
    default: true
  },
  registrationEnabled: {
    type: Boolean,
    default: true
  },
  RegistrationEnabled: {
    type: Boolean,
    default: true
  },
  allowGuestDownloads: {
    type: Boolean,
    default: false
  },
  guestDailyDownloadLimit: {
    type: Number,
    default: 3
  },
  lock4KForVip: {
    type: Boolean,
    default: true
  },
  allowPayments: {
    type: Boolean,
    default: true
  },
  platformToggles: {
    youtube: { type: Boolean, default: true },
    instagram: { type: Boolean, default: true },
    tiktok: { type: Boolean, default: true },
    facebook: { type: Boolean, default: true },
    vimeo: { type: Boolean, default: true }
  },
  blockedDomains: {
    type: [String],
    default: []
  },
  maxFileSizeMB: {
    type: Number,
    default: 4096
  },

  // Payment Gateways
  vipMonthlyPriceINR: {
    type: Number,
    default: 99
  },
  vipAnnualPriceINR: {
    type: Number,
    default: 799
  },
  vipLifetimePriceINR: {
    type: Number,
    default: 1999
  },
  razorpayEnabled: {
    type: Boolean,
    default: true
  },
  razorpayKeyId: {
    type: String,
    default: ''
  },
  razorpayKeySecret: {
    type: String,
    default: ''
  },
  stripeEnabled: {
    type: Boolean,
    default: false
  },
  stripePublishableKey: {
    type: String,
    default: ''
  },
  stripeSecretKey: {
    type: String,
    default: ''
  },
  turnstileEnabled: {
    type: Boolean,
    default: false
  },
  turnstileSiteKey: {
    type: String,
    default: ''
  },
  turnstileSecretKey: {
    type: String,
    default: ''
  },

  announcementMessage: {
    type: String,
    default: ''
  },

  // Engine & Performance Settings
  defaultThreads: {
    type: Number,
    default: 64
  },
  DefaultThreads: {
    type: Number,
    default: 64
  },
  maxThreads: {
    type: Number,
    default: 256
  },
  MaxThreads: {
    type: Number,
    default: 256
  },
  strictCdnMaxThreads: {
    type: Number,
    default: 32
  },
  StrictCdnMaxThreads: {
    type: Number,
    default: 32
  },
  openCdnMaxThreads: {
    type: Number,
    default: 128
  },
  freeMaxSpeedMBps: {
    type: Number,
    default: 15
  },
  vipMaxSpeedMBps: {
    type: Number,
    default: 0
  },
  platformThreadCaps: {
    type: mongoose.Schema.Types.Mixed,
    default: () => ({ youtube: 64, instagram: 24, tiktok: 24, directCdn: 128 })
  },
  hlsChunkConcurrency: {
    type: Number,
    default: 16
  },
  ramCacheMaxMB: {
    type: Number,
    default: 512
  },
  enableTelemetry: {
    type: Boolean,
    default: true
  },
  youtubeCookie: {
    type: String,
    default: ''
  },
  youtubeCookieUpdatedAt: {
    type: Date,
    default: null
  },
  updatedAt: {
    type: Date,
    default: Date.now
  }
}, { strict: true });

module.exports = mongoose.model('AppConfig', AppConfigSchema);
