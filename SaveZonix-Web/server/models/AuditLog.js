const mongoose = require('mongoose');
const { getRetentionDays } = require('../config/env');

// [TODO: Set RETENTION_DAYS_AUDIT_LOG in .env after confirming exact DPDP retention window]
const AUDIT_LOG_TTL_SECONDS = getRetentionDays('RETENTION_DAYS_AUDIT_LOG', 90) * 86400;

const AuditLogSchema = new mongoose.Schema({
  adminId: {
    type: mongoose.Schema.Types.Mixed,
    default: null
  },
  adminEmail: {
    type: String,
    default: 'System',
    index: true
  },
  action: {
    type: String,
    required: true,
    index: true
  },
  targetType: {
    type: String,
    enum: ['User', 'Plan', 'Settings', 'Coupon', 'Payment', 'System'],
    default: 'System'
  },
  targetId: {
    type: String,
    default: null
  },
  details: {
    type: mongoose.Schema.Types.Mixed,
    default: {}
  },
  ipAddress: {
    type: String,
    default: '' // Stores HMAC-SHA256 hash only
  },
  timestamp: {
    type: Date,
    default: Date.now,
    expires: AUDIT_LOG_TTL_SECONDS
  }
});

AuditLogSchema.index({ action: 1, timestamp: -1 });

module.exports = mongoose.model('AuditLog', AuditLogSchema);
