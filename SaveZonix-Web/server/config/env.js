const crypto = require('crypto');

const KNOWN_INSECURE_SECRETS = new Set([
  'savezonix_default_jwt_secret',
  'savezonix_super_secret_jwt_key_2026',
  'savezonix_admin_2026',
  'savezonix_admin_secret_2026',
  'savezonix_pepper_secret_2026_x9k2',
  'savezonix_stream_signing_secret_2026',
  'admin123',
  'zaid123',
  'REPLACE_WITH_YOUR_64_CHAR_RANDOM_JWT_SECRET',
  'change_me',
  'secret'
]);

const KNOWN_INSECURE_SECRET_HASHES = new Set([
  crypto.createHash('sha256').update('Zaid').update('@9999201255').digest('hex'),
  '7f184bb19df2213eb97d9f8c2bc0a27a82831a5be604a334e2a622a40cc51aa9',
]);

const ephemeralSecrets = {
  jwt: null,
  otp: null,
  stream: null
};

const warnedKeys = new Set();

function warnOnce(key, message) {
  if (!warnedKeys.has(key)) {
    warnedKeys.add(key);
    console.warn(`[SecurityConfig] ${message}`);
  }
}

function isProduction() {
  return process.env.NODE_ENV === 'production';
}

function isPrivateMode() {
  // Local loopback Electron desktop app opens straight into the downloader utility unless opted into lock
  if (
    process.env.DESKTOP_LOCAL === 'true' &&
    String(process.env.DESKTOP_PRIVATE_MODE || '').trim().toLowerCase() !== 'true'
  ) {
    return false;
  }
  const raw = process.env.PRIVATE_MODE;
  if (raw === undefined || raw === null || String(raw).trim() === '') {
    // Fail-closed private access unless explicitly disabled with PRIVATE_MODE=false
    return true;
  }
  return String(raw).trim().toLowerCase() !== 'false';
}

function getAllowedEmails() {
  const raw = String(process.env.ALLOWED_EMAILS || '');
  return new Set(
    raw
      .split(',')
      .map((entry) => entry.trim().toLowerCase())
      .filter(Boolean)
  );
}

function isEmailAllowedInPrivateMode(email) {
  if (!isPrivateMode()) return true;
  const normalized = String(email || '').trim().toLowerCase();
  if (!normalized) return false;
  return getAllowedEmails().has(normalized);
}

function isLivePaymentsAllowed() {
  return String(process.env.ALLOW_LIVE_PAYMENTS || '').trim().toLowerCase() === 'true';
}

function getPaymentMode(keyIdOverride = null) {
  const effectiveKeyId = String(keyIdOverride !== null ? keyIdOverride : (process.env.RAZORPAY_KEY_ID || '')).trim();
  return effectiveKeyId.startsWith('rzp_live_') ? 'live' : 'test';
}

function assertPaymentModeSafe(keyIdOverride = null) {
  const mode = getPaymentMode(keyIdOverride);
  if (mode === 'live' && !isLivePaymentsAllowed()) {
    throw new Error('CRITICAL PAYMENT SAFETY ERROR: Live Razorpay key (rzp_live_*) detected while ALLOW_LIVE_PAYMENTS!="true". Refusing to run.');
  }
  return mode;
}

const CURRENT_POLICY_VERSION = '2026-11-28';

// [TODO: Set exact RETENTION_DAYS_* values in .env after confirming DPDP retention schedule]
function getRetentionDays(envKey, fallbackDays = 30) {
  const parsed = Number(process.env[envKey]);
  if (Number.isFinite(parsed) && parsed >= 1 && parsed <= 3650) {
    return Math.floor(parsed);
  }
  return fallbackDays;
}

function isUsableSecret(value) {
  if (typeof value !== 'string') return false;
  const trimmed = value.trim();
  if (trimmed.length < 16) return false;
  if (KNOWN_INSECURE_SECRETS.has(trimmed)) return false;
  const digest = crypto.createHash('sha256').update(trimmed).digest('hex');
  if (KNOWN_INSECURE_SECRET_HASHES.has(digest)) return false;
  if (trimmed.startsWith('REPLACE_WITH_')) return false;
  return true;
}

function getOrGenerateEphemeral(slot, label) {
  if (!ephemeralSecrets[slot]) {
    ephemeralSecrets[slot] = crypto.randomBytes(32).toString('hex');
    warnOnce(
      slot,
      `${label} is missing or uses a weak/default placeholder. Generated ephemeral non-production secret for this process.`
    );
  }
  return ephemeralSecrets[slot];
}

function getJwtSecret() {
  const configured = process.env.JWT_SECRET;
  if (isUsableSecret(configured)) {
    return configured.trim();
  }
  if (isProduction()) {
    throw new Error('CRITICAL SECURITY ERROR: JWT_SECRET must be set to a strong non-default secret (>= 16 chars) in production.');
  }
  return getOrGenerateEphemeral('jwt', 'JWT_SECRET');
}

function getOtpSecret() {
  const configured = process.env.OTP_SECRET;
  if (isUsableSecret(configured)) {
    return configured.trim();
  }
  if (isUsableSecret(process.env.JWT_SECRET)) {
    return crypto
      .createHmac('sha256', process.env.JWT_SECRET.trim())
      .update('savezonix-otp-pepper-domain-v1')
      .digest('hex');
  }
  if (isProduction()) {
    throw new Error('CRITICAL SECURITY ERROR: OTP_SECRET (or strong JWT_SECRET) must be configured in production.');
  }
  return getOrGenerateEphemeral('otp', 'OTP_SECRET');
}

function getStreamSecret() {
  const configured = process.env.STREAM_SECRET;
  if (isUsableSecret(configured)) {
    return configured.trim();
  }
  if (isUsableSecret(process.env.JWT_SECRET)) {
    return crypto
      .createHmac('sha256', process.env.JWT_SECRET.trim())
      .update('savezonix-stream-signing-domain-v1')
      .digest('hex');
  }
  if (isProduction()) {
    throw new Error('CRITICAL SECURITY ERROR: STREAM_SECRET (or strong JWT_SECRET) must be configured in production.');
  }
  return getOrGenerateEphemeral('stream', 'STREAM_SECRET');
}

function getAdminKey() {
  const configured = process.env.ADMIN_KEY;
  if (isUsableSecret(configured)) {
    return configured.trim();
  }
  if (configured && configured.trim()) {
    warnOnce('adminKey', 'ADMIN_KEY uses a weak/compromised default and has been disabled. Use Admin JWT authentication or set a new strong ADMIN_KEY.');
  }
  return null;
}

/**
 * Constant-time string comparison using SHA-256 digests to avoid length side-channels.
 */
function timingSafeEqualStr(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || !a || !b) {
    return false;
  }
  const digestA = crypto.createHash('sha256').update(a).digest();
  const digestB = crypto.createHash('sha256').update(b).digest();
  return crypto.timingSafeEqual(digestA, digestB);
}

module.exports = {
  KNOWN_INSECURE_SECRETS,
  isProduction,
  isPrivateMode,
  getAllowedEmails,
  isEmailAllowedInPrivateMode,
  isLivePaymentsAllowed,
  getPaymentMode,
  assertPaymentModeSafe,
  CURRENT_POLICY_VERSION,
  getRetentionDays,
  isUsableSecret,
  getJwtSecret,
  getOtpSecret,
  getStreamSecret,
  getAdminKey,
  timingSafeEqualStr
};
