const mongoose = require('mongoose');

const UserSchema = new mongoose.Schema({
  id: {
    type: String,
    trim: true
  },
  Id: {
    type: String,
    trim: true
  },
  name: {
    type: String,
    trim: true,
    default: 'SaveZonix User'
  },
  FullName: {
    type: String,
    trim: true
  },
  email: {
    type: String,
    lowercase: true,
    trim: true,
    required: true,
    index: true
  },
  Email: {
    type: String,
    lowercase: true,
    trim: true,
    index: true
  },
  password: {
    type: String
  },
  PasswordHash: {
    type: String
  },
  passwordHash: {
    type: String
  },
  role: {
    type: String,
    enum: ['guest', 'free', 'premium', 'admin', 'User', 'Admin'],
    default: 'free',
    index: true
  },
  Role: {
    type: String
  },
  emailConfirmed: {
    type: Boolean,
    default: false
  },
  planId: {
    type: mongoose.Schema.Types.ObjectId,
    ref: 'Plan',
    default: null,
    index: true
  },
  planSlug: {
    type: String,
    default: 'free'
  },
  isActive: {
    type: Boolean,
    default: true
  },
  IsActive: {
    type: Boolean
  },
  tokenVersion: {
    type: Number,
    default: 0
  },
  passwordChangedAt: {
    type: Date,
    default: null
  },
  consentAccepted: {
    type: Boolean,
    default: false
  },
  consentAcceptedAt: {
    type: Date,
    default: null
  },
  consentPolicyVersion: {
    type: String,
    default: null
  },
  isAdultDeclared: {
    type: Boolean,
    default: false
  },
  marketingOptIn: {
    type: Boolean,
    default: false
  },
  marketingOptInAt: {
    type: Date,
    default: null
  },
  isBanned: {
    type: Boolean,
    default: false,
    index: true
  },
  bannedReason: {
    type: String,
    default: null
  },
  isVip: {
    type: Boolean,
    default: false
  },
  IsVip: {
    type: Boolean
  },
  vipPlan: {
    type: String,
    default: 'free'
  },
  VipPlan: {
    type: String
  },
  vipExpiresAt: {
    type: Date,
    default: null
  },
  VipExpiresAt: {
    type: Date,
    default: null
  },
  // Custom admin overrides per user
  customDailyLimit: {
    type: Number,
    default: null // null means inherit from Plan
  },
  customMaxQuality: {
    type: String,
    default: null // null means inherit from Plan
  },
  dailyDownloads: {
    type: Number,
    default: 0
  },
  totalDownloadsCount: {
    type: Number,
    default: 0
  },
  lastDownloadDate: {
    type: String,
    default: () => new Date().toISOString().split('T')[0]
  },
  lastActiveAt: {
    type: Date,
    default: Date.now
  },
  createdAt: {
    type: Date,
    default: Date.now,
    index: true
  }
}, { strict: true });

UserSchema.index({ isVip: 1, role: 1 });

function stripSecrets(_doc, ret) {
  delete ret.password;
  delete ret.PasswordHash;
  delete ret.passwordHash;
  return ret;
}

UserSchema.set('toJSON', { transform: stripSecrets });
UserSchema.set('toObject', { transform: stripSecrets });

module.exports = mongoose.model('User', UserSchema);
