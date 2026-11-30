const mongoose = require('mongoose');
const { getRetentionDays } = require('../config/env');

// [TODO: Set RETENTION_DAYS_DOWNLOAD_HISTORY in .env after confirming exact DPDP retention window]
const DOWNLOAD_HISTORY_TTL_SECONDS = getRetentionDays('RETENTION_DAYS_DOWNLOAD_HISTORY', 30) * 86400;

const DownloadHistorySchema = new mongoose.Schema({
  taskId: {
    type: String,
    default: null,
    index: true
  },
  downloadType: {
    type: String,
    enum: ['guest', 'user', 'admin'],
    default: 'guest',
    index: true
  },
  downloadSource: {
    type: String,
    enum: ['web', 'extension', 'desktop'],
    default: 'web',
    index: true
  },
  source: {
    type: String,
    default: 'web',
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
  fileSize: {
    type: Number,
    default: 0
  },
  downloadSpeedMBps: {
    type: Number,
    default: 0
  },
  peakSpeedMBps: {
    type: Number,
    default: 0
  },
  format: {
    type: String,
    default: 'mp4'
  },
  status: {
    type: String,
    enum: ['Completed', 'Failed', 'Downloading', 'Corrupted', 'Cancelled'],
    default: 'Completed'
  },
  downloadStrategy: {
    type: String,
    default: null
  },
  playlistCode: {
    type: String,
    default: null
  },
  userId: {
    type: mongoose.Schema.Types.Mixed,
    default: null,
    index: true
  },
  ipAddress: {
    type: String,
    default: '' // Stores HMAC-SHA256 hash only (never raw IP)
  },
  createdAt: {
    type: Date,
    default: Date.now,
    expires: DOWNLOAD_HISTORY_TTL_SECONDS
  }
});

DownloadHistorySchema.index({ userId: 1, createdAt: -1 });
DownloadHistorySchema.index({ ipAddress: 1, downloadType: 1, createdAt: -1 });
DownloadHistorySchema.index({ status: 1, createdAt: -1 });

module.exports = mongoose.model('DownloadHistory', DownloadHistorySchema);
