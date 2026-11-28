/**
 * Privacy / PII Cleanup Script (Phase 4.3)
 *
 * Unsets raw URLs, titles, thumbnails, filenames, and raw User-Agents from old records,
 * and replaces unhashed raw IP addresses with HMAC-SHA256 hashes.
 *
 * SAFETY: Defaults to --dry-run (read-only counts). Pass --apply (or --execute) to mutate DB.
 */
const path = require('path');

function requireServerDep(name) {
  try {
    return require(name);
  } catch {
    return require(path.resolve(__dirname, '../server/node_modules', name));
  }
}

const mongoose = requireServerDep('mongoose');
requireServerDep('dotenv').config({ path: path.resolve(__dirname, '../server/.env') });
requireServerDep('dotenv').config({ path: path.resolve(__dirname, '../.env') });

const DownloadHistory = require('../server/models/DownloadHistory');
const UsageLog = require('../server/models/UsageLog');
const Feedback = require('../server/models/Feedback');
const AuditLog = require('../server/models/AuditLog');
const { hashIpAddress } = require('../server/utils/sanitize');

const APPLY_CHANGES = process.argv.includes('--apply') || process.argv.includes('--execute');
const MONGO_URI = process.env.MONGO_URI || '';

const LEGACY_HISTORY_FILTER = {
  $or: [
    { url: { $exists: true } },
    { originalUrl: { $exists: true } },
    { title: { $exists: true } },
    { thumbnailUrl: { $exists: true } },
    { fileName: { $exists: true } }
  ]
};

const LEGACY_USAGE_FILTER = {
  $or: [
    { url: { $exists: true } },
    { originalUrl: { $exists: true } }
  ]
};

const LEGACY_FEEDBACK_UA_FILTER = {
  userAgent: { $exists: true, $ne: '' }
};

const RAW_IP_REGEX = /^[0-9a-fA-F:.]{3,45}$/; // Matches plaintext IPv4/IPv6 (<64-char SHA-256 hex)

async function run() {
  if (!MONGO_URI) {
    console.log('[strip-pii] Mode:', APPLY_CHANGES ? 'APPLY (MUTATING)' : 'DRY-RUN (default read-only)');
    console.log('[strip-pii] Notice: MONGO_URI is not set in environment. Configure MONGO_URI in .env before running against MongoDB.');
    console.log('[strip-pii] Planned operations:');
    console.log('  1. DownloadHistory -> $unset { url, originalUrl, title, thumbnailUrl, fileName } + HMAC-hash unhashed ipAddress');
    console.log('  2. UsageLog        -> $unset { url, originalUrl } + HMAC-hash unhashed ipAddress');
    console.log('  3. Feedback        -> $unset { userAgent } + HMAC-hash unhashed ip');
    console.log('  4. AuditLog        -> HMAC-hash unhashed ipAddress');
    return;
  }

  console.log(`[strip-pii] Connecting to MongoDB (${APPLY_CHANGES ? 'APPLY MODE — WILL MODIFY RECORDS' : 'DRY-RUN MODE — NO WRITES'})...`);
  await mongoose.connect(MONGO_URI, { serverSelectionTimeoutMS: 5000 });

  try {
    const historyLegacyCount = await DownloadHistory.countDocuments(LEGACY_HISTORY_FILTER);
    const historyRawIpCount = await DownloadHistory.countDocuments({ ipAddress: { $regex: RAW_IP_REGEX } });
    const usageLegacyCount = await UsageLog.countDocuments(LEGACY_USAGE_FILTER);
    const usageRawIpCount = await UsageLog.countDocuments({ ipAddress: { $regex: RAW_IP_REGEX } });
    const feedbackUaCount = await Feedback.countDocuments(LEGACY_FEEDBACK_UA_FILTER);
    const feedbackRawIpCount = await Feedback.countDocuments({ ip: { $regex: RAW_IP_REGEX } });
    const auditRawIpCount = await AuditLog.countDocuments({ ipAddress: { $regex: RAW_IP_REGEX } });

    console.log('[strip-pii] Scan counts:');
    console.log(`  DownloadHistory legacy URL/title/thumb/fileName docs: ${historyLegacyCount}`);
    console.log(`  DownloadHistory raw ipAddress docs:                   ${historyRawIpCount}`);
    console.log(`  UsageLog legacy URL docs:                             ${usageLegacyCount}`);
    console.log(`  UsageLog raw ipAddress docs:                          ${usageRawIpCount}`);
    console.log(`  Feedback non-empty userAgent docs:                    ${feedbackUaCount}`);
    console.log(`  Feedback raw ip docs:                                 ${feedbackRawIpCount}`);
    console.log(`  AuditLog raw ipAddress docs:                          ${auditRawIpCount}`);

    if (!APPLY_CHANGES) {
      console.log('\n[strip-pii] DRY-RUN complete. Zero records modified.');
      console.log('[strip-pii] To apply cleanup permanently, run: node scripts/strip-pii.js --apply');
      return;
    }

    const histUnset = await DownloadHistory.updateMany(LEGACY_HISTORY_FILTER, {
      $unset: { url: '', originalUrl: '', title: '', thumbnailUrl: '', fileName: '' }
    });
    const usageUnset = await UsageLog.updateMany(LEGACY_USAGE_FILTER, {
      $unset: { url: '', originalUrl: '' }
    });
    const fbUnset = await Feedback.updateMany(LEGACY_FEEDBACK_UA_FILTER, {
      $unset: { userAgent: '' }
    });

    const hashCollectionIps = async (Model, field) => {
      let updated = 0;
      const cursor = Model.find({ [field]: { $regex: RAW_IP_REGEX } }).cursor();
      for await (const doc of cursor) {
        const raw = doc[field];
        if (raw && raw.length < 64) {
          await Model.updateOne({ _id: doc._id }, { $set: { [field]: hashIpAddress(raw) } });
          updated += 1;
        }
      }
      return updated;
    };

    const histIpUpdated = await hashCollectionIps(DownloadHistory, 'ipAddress');
    const usageIpUpdated = await hashCollectionIps(UsageLog, 'ipAddress');
    const fbIpUpdated = await hashCollectionIps(Feedback, 'ip');
    const auditIpUpdated = await hashCollectionIps(AuditLog, 'ipAddress');

    console.log('[strip-pii] Cleanup applied:');
    console.log(`  DownloadHistory unset: ${histUnset.modifiedCount}, IPs hashed: ${histIpUpdated}`);
    console.log(`  UsageLog unset:        ${usageUnset.modifiedCount}, IPs hashed: ${usageIpUpdated}`);
    console.log(`  Feedback unset UA:     ${fbUnset.modifiedCount}, IPs hashed: ${fbIpUpdated}`);
    console.log(`  AuditLog IPs hashed:   ${auditIpUpdated}`);
  } finally {
    await mongoose.disconnect().catch(() => {});
  }
}

run().catch((err) => {
  console.error('[strip-pii] Error:', err.message);
  process.exit(1);
});
