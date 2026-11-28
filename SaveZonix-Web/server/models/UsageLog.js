const mongoose = require('mongoose');
const { getRetentionDays } = require('../config/env');

// [TODO: Set RETENTION_DAYS_USAGE_LOG in .env after confirming exact DPDP retention window]
const USAGE_LOG_TTL_SECONDS = getRetentionDays('RETENTION_DAYS_USAGE_LOG', 30) * 86400;

const UsageLogSchema = new mongoose.Schema({
  userId: {
    type: mongoose.Schema.Types.Mixed,
    default: null,
    index: true
  },
  guestFingerprint: {
    type: String,
    default: null,
    index: true
  },
  ipAddress: {
    type: String,
    default: '', // Stores HMAC-SHA256 hash only (never raw IP)
    index: true
  },
  platform: {
    type: String,
    default: 'YouTube'
  },
  quality: {
    type: String,
    default: '720p'
  },
  format: {
    type: String,
    default: 'mp4'
  },
  fileSizeBytes: {
    type: Number,
    default: 0
  },
  status: {
    type: String,
    enum: ['completed', 'failed', 'blocked'],
    default: 'completed',
    index: true
  },
  timestamp: {
    type: Date,
    default: Date.now,
    expires: USAGE_LOG_TTL_SECONDS
  }
});

UsageLogSchema.index({ userId: 1, timestamp: -1 });
UsageLogSchema.index({ guestFingerprint: 1, timestamp: -1 });
UsageLogSchema.index({ ipAddress: 1, timestamp: -1 });

module.exports = mongoose.model('UsageLog', UsageLogSchema);
