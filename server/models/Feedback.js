const mongoose = require('mongoose');
const { getRetentionDays } = require('../config/env');

// [TODO: Set RETENTION_DAYS_FEEDBACK in .env after confirming exact DPDP retention window]
const FEEDBACK_TTL_SECONDS = getRetentionDays('RETENTION_DAYS_FEEDBACK', 90) * 86400;

const FeedbackSchema = new mongoose.Schema({
  source: { type: String, default: 'web' },
  rating: { type: Number, default: 0 },
  reasons: [{ type: String }],
  comment: { type: String, default: '' },
  email: { type: String, default: '' }, // Optional
  ip: { type: String, default: '' }, // Stores HMAC-SHA256 hash only
  createdAt: {
    type: Date,
    default: Date.now,
    expires: FEEDBACK_TTL_SECONDS
  }
});

module.exports = mongoose.model('Feedback', FeedbackSchema);
