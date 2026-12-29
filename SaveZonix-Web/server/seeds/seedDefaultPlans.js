const mongoose = require('mongoose');
const path = require('path');
require('dotenv').config({ path: path.resolve(__dirname, '../.env') });
require('dotenv').config({ path: path.resolve(__dirname, '../../.env') });

const Plan = require('../models/Plan');
const AppConfig = require('../models/AppConfig');

const defaultPlans = [
  {
    name: 'Free',
    slug: 'free',
    priceINR: 0,
    priceUSD: 0,
    billingPeriod: 'monthly',
    dailyDownloadLimit: 3,
    monthlyDownloadLimit: 150,
    maxVideoQuality: '720p',
    maxAudioQuality: 128,
    allowedFormats: ['mp4', 'mp3'],
    playlistDownload: false,
    maxPlaylistItems: 0,
    concurrentDownloads: 1,
    maxFileSizeMB: 500,
    speedPriority: 'standard',
    ads: true,
    isActive: true,
    isPopular: false,
    sortOrder: 1
  },
  {
    name: 'Basic',
    slug: 'basic',
    priceINR: 49,
    priceUSD: 0.99,
    billingPeriod: 'monthly',
    dailyDownloadLimit: 25,
    monthlyDownloadLimit: 500,
    maxVideoQuality: '1080p',
    maxAudioQuality: 192,
    allowedFormats: ['mp4', 'webm', 'mp3', 'm4a'],
    playlistDownload: true,
    maxPlaylistItems: 10,
    concurrentDownloads: 2,
    maxFileSizeMB: 2048,
    speedPriority: 'standard',
    ads: false,
    isActive: true,
    isPopular: false,
    sortOrder: 2
  },
  {
    name: 'Pro',
    slug: 'pro',
    priceINR: 99,
    priceUSD: 1.99,
    billingPeriod: 'monthly',
    dailyDownloadLimit: 100,
    monthlyDownloadLimit: 2000,
    maxVideoQuality: '4K',
    maxAudioQuality: 320,
    allowedFormats: ['mp4', 'webm', 'mp3', 'm4a'],
    playlistDownload: true,
    maxPlaylistItems: 50,
    concurrentDownloads: 5,
    maxFileSizeMB: 10240,
    speedPriority: 'high',
    ads: false,
    isActive: true,
    isPopular: true,
    sortOrder: 3
  },
  {
    name: 'Ultimate',
    slug: 'ultimate',
    priceINR: 199,
    priceUSD: 3.99,
    billingPeriod: 'monthly',
    dailyDownloadLimit: -1, // Unlimited
    monthlyDownloadLimit: -1, // Unlimited
    maxVideoQuality: '4K',
    maxAudioQuality: 320,
    allowedFormats: ['mp4', 'webm', 'mp3', 'm4a'],
    playlistDownload: true,
    maxPlaylistItems: 500,
    concurrentDownloads: 10,
    maxFileSizeMB: 51200,
    speedPriority: 'ultra',
    ads: false,
    isActive: true,
    isPopular: false,
    sortOrder: 4
  }
];

async function seedDefaultPlansOnly({ disconnect = true } = {}) {
  const MONGO_URI = process.env.MONGO_URI || 'mongodb://localhost:27017/saveZonix';
  if (mongoose.connection.readyState !== 1) {
    console.log('[Seed] Connecting to MongoDB...');
    await mongoose.connect(MONGO_URI);
  }

  // 1. Seed or Upsert Plans
  for (const planData of defaultPlans) {
    const existing = await Plan.findOne({ slug: planData.slug });
    if (!existing) {
      await Plan.create(planData);
      console.log(`[Seed] Created plan: ${planData.name} (${planData.slug})`);
    } else {
      console.log(`[Seed] Plan already exists: ${planData.name} (${planData.slug})`);
    }
  }

  // 2. Ensure AppConfig exists with standard limits (admin accounts are seeded exclusively via seedDatabase.js)
  let config = await AppConfig.findOne();
  if (!config) {
    config = await AppConfig.create({
      guestDailyLimit: 3,
      guestMaxQuality: '720p',
      freeDailyLimit: 3,
      freeMaxQuality: '720p',
      onQualityExceeded: 'popup',
      vipMonthlyPriceINR: 99,
      vipAnnualPriceINR: 799,
      vipLifetimePriceINR: 1999
    });
    console.log('[Seed] Created default AppConfig');
  } else {
    if (config.guestDailyLimit === 2 || config.freeDailyLimit === 5 || config.freeDailyLimit === 10) {
      config.guestDailyLimit = 3;
      config.freeDailyLimit = 3;
      await config.save();
      console.log('[Seed] Updated AppConfig daily limits to 3');
    }
  }

  // Ensure Free Plan in database has dailyDownloadLimit = 3
  await Plan.updateOne({ slug: 'free' }, { $set: { dailyDownloadLimit: 3 } });

  console.log('[Seed] Default plans seeding complete!');
  if (disconnect) {
    await mongoose.disconnect();
  }
}

if (require.main === module) {
  seedDefaultPlansOnly({ disconnect: true })
    .then(() => process.exit(0))
    .catch((err) => {
      console.error('[Seed] Error:', err);
      process.exit(1);
    });
}

module.exports = { seedDefaultPlansOnly, defaultPlans };
