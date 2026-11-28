const mongoose = require('mongoose');
const { getRetentionDays } = require('../config/env');

// [TODO: Set RETENTION_DAYS_CONTACT in .env if different from 90 days]
const CONTACT_TTL_SECONDS = getRetentionDays('RETENTION_DAYS_CONTACT', 90) * 86400;

const ContactMessageSchema = new mongoose.Schema({
  name: { type: String, required: true, trim: true, maxlength: 120 },
  email: { type: String, required: true, lowercase: true, trim: true, maxlength: 160 },
  subject: { type: String, default: 'general', trim: true, maxlength: 100 },
  message: { type: String, required: true, trim: true, maxlength: 4000 },
  ipHash: { type: String, default: '' }, // Stores HMAC-SHA256 hash only
  emailDispatched: { type: Boolean, default: false },
  createdAt: {
    type: Date,
    default: Date.now,
    expires: CONTACT_TTL_SECONDS
  }
});

module.exports = mongoose.model('ContactMessage', ContactMessageSchema);
