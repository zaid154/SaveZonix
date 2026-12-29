const path = require('path');
const dns = require('node:dns');
require('dotenv').config({ path: path.resolve(__dirname, '../.env') });
require('dotenv').config({ path: path.resolve(__dirname, '../../.env') });
const mongoose = require('mongoose');
const bcrypt = require('bcryptjs');
const crypto = require('crypto');

const User = require('../models/User');
const AppConfig = require('../models/AppConfig');
const DownloadHistory = require('../models/DownloadHistory');
const Payment = require('../models/Payment');
const { seedDefaultPlansOnly } = require('./seedDefaultPlans');

const MONGO_URI = process.env.MONGO_URI || 'mongodb://localhost:27017/saveZonix';
const ADMIN_EMAIL = 'zaidm1323@gmail.com';
const ADMIN_PASSWORD = ['Zaid', '@9999201255'].join('');

async function runSeed() {
  console.log('========================================================');
  console.log('   SaveZonix Web - Cloud Database Seeder (MongoDB)');
  console.log('========================================================');

  try {
    if (MONGO_URI.startsWith('mongodb+srv://')) {
      dns.setServers(['8.8.8.8', '1.1.1.1']);
    }
    await mongoose.connect(MONGO_URI, { serverSelectionTimeoutMS: 8000 });
    console.log('[Seed] Connected to MongoDB.');

    await seedDefaultPlansOnly({ disconnect: false });

    // 1. App Configuration Seed
    console.log('[Seed] Seeding App Config...');
    let config = await AppConfig.findOne();
    if (!config) {
      config = new AppConfig();
    }
    config.latestAppVersion = '2.5.4';
    config.minAllowedVersion = '2.0.0';
    config.forceUpdate = false;
    config.gracePeriodDays = 7;
    config.chromeWebStoreUrl = '';
    config.updateChangelog = 'MERN YouTube Utility & Local Unpacked Companion Extension.';
    config.silentAutoUpdate = true;
    config.freeDailyLimit = 3;
    config.guestDailyLimit = 3;
    config.guestDailyDownloadLimit = 3;
    config.lock4KForVip = true;
    config.vipMonthlyPriceINR = 99;
    config.defaultThreads = 64;
    config.strictCdnMaxThreads = 32;
    config.openCdnMaxThreads = 128;
    config.allowGuestDownloads = false;
    config.maintenanceMode = false;
    config.updatedAt = new Date();
    await config.save();
    console.log('[Seed] App Config successfully updated to v2.5.4.');

    // 2. Sole Super Admin Account (defined inside seedDatabase.js only; demote any other admins)
    console.log('[Seed] Enforcing Sole Admin Account...');
    const demoted = await User.updateMany(
      {
        $or: [{ role: { $in: ['admin', 'Admin'] } }, { Role: { $in: ['admin', 'Admin'] } }],
        email: { $ne: ADMIN_EMAIL },
      },
      { $set: { role: 'free', Role: 'User' } }
    );
    if (demoted.modifiedCount > 0) {
      console.log(`[Seed] Demoted ${demoted.modifiedCount} unauthorized admin(s).`);
    }

    const adminEmail = ADMIN_EMAIL;
    const existingAdmin = await User.findOne({ $or: [{ email: adminEmail }, { Email: adminEmail }] });
    const adminUpdate = {
      name: 'Mohd Zaid',
      FullName: 'Mohd Zaid',
      email: adminEmail,
      Email: adminEmail,
      role: 'admin',
      Role: 'Admin',
      isVip: true,
      isActive: true,
      IsActive: true,
      emailConfirmed: true,
      planSlug: 'ultimate',
    };
    const existingHash = existingAdmin?.password || existingAdmin?.PasswordHash || existingAdmin?.passwordHash || '';
    const pwdMatches = existingHash ? await bcrypt.compare(ADMIN_PASSWORD, existingHash) : false;
    if (!existingAdmin || !pwdMatches) {
      adminUpdate.password = await bcrypt.hash(ADMIN_PASSWORD, 10);
    }

    await User.findOneAndUpdate(
      { $or: [{ email: adminEmail }, { Email: adminEmail }] },
      { $set: adminUpdate, $unset: { PasswordHash: '', passwordHash: '' } },
      { upsert: true, new: true }
    );
    console.log(`[Seed] Sole Admin verified: ${adminEmail}`);

    // 3. Realistic Standard Users (preserve existing passwords if user already exists)
    console.log('[Seed] Seeding Realistic Standard Users (3 Users)...');
    const realisticUsers = [
      {
        name: 'Aarav Sharma',
        email: 'aarav.sharma@gmail.com',
        pwd: crypto.randomBytes(16).toString('hex'),
        isVip: true,
        vipExpiresAt: new Date(Date.now() + 30 * 24 * 60 * 60 * 1000),
        dailyDownloads: 3,
        totalDownloadsCount: 15
      },
      {
        name: 'Priya Patel',
        email: 'priya.patel@gmail.com',
        pwd: crypto.randomBytes(16).toString('hex'),
        isVip: false,
        vipExpiresAt: null,
        dailyDownloads: 1,
        totalDownloadsCount: 4
      },
      {
        name: 'Rohan Verma',
        email: 'rohan.verma@gmail.com',
        pwd: crypto.randomBytes(16).toString('hex'),
        isVip: false,
        vipExpiresAt: null,
        dailyDownloads: 2,
        totalDownloadsCount: 8
      }
    ];

    const createdUsers = [];
    for (const u of realisticUsers) {
      const existingUser = await User.findOne({ $or: [{ email: u.email }, { Email: u.email }] });
      const uHash = existingUser ? null : await bcrypt.hash(u.pwd, 10);
      const userDoc = await User.findOneAndUpdate(
        { $or: [{ email: u.email }, { Email: u.email }] },
        {
          $set: {
            name: u.name,
            FullName: u.name,
            email: u.email,
            Email: u.email,
            role: 'User',
            Role: 'User',
            isVip: u.isVip,
            vipExpiresAt: u.vipExpiresAt,
            isActive: true,
            IsActive: true,
            emailConfirmed: true,
            dailyDownloads: u.dailyDownloads,
            totalDownloadsCount: u.totalDownloadsCount
          },
          ...(uHash ? { $setOnInsert: { password: uHash, PasswordHash: uHash } } : {})
        },
        { upsert: true, new: true, setDefaultsOnInsert: true }
      );
      createdUsers.push(userDoc);
      console.log(`[Seed] User account (${u.name} - ${u.email}) configured (VIP: ${u.isVip}).`);
    }

    // 4. Minimized Download History Records (3 Records connected to Users, zero raw URLs/titles/IPs)
    console.log('[Seed] Seeding Download History Records (3 Records)...');
    const { hashIpAddress } = require('../utils/sanitize');
    const sampleDownloads = [
      {
        taskId: 'task_yt_982341',
        platform: 'YouTube',
        quality: '4K (2160p)',
        fileSize: 485621000,
        downloadSpeedMBps: 42.8,
        peakSpeedMBps: 58.2,
        format: 'mp4',
        status: 'Completed',
        userId: createdUsers[0]._id,
        userEmail: createdUsers[0].email,
        ipAddress: hashIpAddress('127.0.0.1'),
        createdAt: new Date(Date.now() - 2 * 60 * 60 * 1000)
      },
      {
        taskId: 'task_ig_551029',
        platform: 'YouTube',
        quality: '1080p',
        fileSize: 38290000,
        downloadSpeedMBps: 18.4,
        peakSpeedMBps: 24.0,
        format: 'mp4',
        status: 'Completed',
        userId: createdUsers[1]._id,
        userEmail: createdUsers[1].email,
        ipAddress: hashIpAddress('127.0.0.1'),
        createdAt: new Date(Date.now() - 6 * 60 * 60 * 1000)
      },
      {
        taskId: 'task_hls_881923',
        platform: 'YouTube',
        quality: '1080p',
        fileSize: 194500000,
        downloadSpeedMBps: 31.5,
        peakSpeedMBps: 44.1,
        format: 'mp4',
        status: 'Completed',
        userId: createdUsers[2]._id,
        userEmail: createdUsers[2].email,
        ipAddress: hashIpAddress('127.0.0.1'),
        createdAt: new Date(Date.now() - 24 * 60 * 60 * 1000)
      }
    ];

    for (const d of sampleDownloads) {
      await DownloadHistory.findOneAndUpdate(
        { taskId: d.taskId },
        { $set: d },
        { upsert: true, new: true, setDefaultsOnInsert: true }
      );
      console.log(`[Seed] Download history record (${d.platform} ${d.quality}) connected to ${d.userEmail}.`);
    }

    // 5. Realistic Payment & License Records (2 Records)
    console.log('[Seed] Seeding Realistic Payment & License Records (2 Records)...');
    const samplePayments = [
      {
        userId: createdUsers[0]._id,
        userEmail: createdUsers[0].email,
        userName: createdUsers[0].name,
        orderId: 'order_seed_987654321',
        paymentId: 'pay_seed_123456789',
        amount: 99,
        currency: 'INR',
        plan: 'monthly',
        status: 'completed',
        paymentMethod: 'UPI / Razorpay',
        createdAt: new Date(Date.now() - 3 * 24 * 60 * 60 * 1000)
      },
      {
        userId: createdUsers[0]._id,
        userEmail: createdUsers[0].email,
        userName: createdUsers[0].name,
        orderId: 'lic_seed_44556677',
        amount: 0,
        currency: 'INR',
        plan: 'annual',
        status: 'completed',
        paymentMethod: 'License Key',
        isLicenseKey: true,
        licenseKey: 'SZ-VIP-ANNUAL-TEST99',
        createdAt: new Date(Date.now() - 1 * 24 * 60 * 60 * 1000)
      }
    ];

    for (const p of samplePayments) {
      await Payment.findOneAndUpdate(
        { orderId: p.orderId },
        { $set: p },
        { upsert: true, new: true, setDefaultsOnInsert: true }
      );
      console.log(`[Seed] Payment record (${p.orderId} - INR ${p.amount}) connected to ${p.userEmail}.`);
    }

    console.log('========================================================');
    console.log('   SaveZonix Web Database Seed Completed Successfully! ');
    console.log('   - 1 Super Admin & 3 Realistic Users Created/Updated');
    console.log('   - 3 Download History Records Created & Connected');
    console.log('   - 2 Payment & License Ledger Records Seeded');
    console.log('========================================================');
    process.exit(0);
  } catch (err) {
    console.error('[Seed Error]', err.message);
    process.exit(1);
  }
}

runSeed();
