const crypto = require('crypto');
const { getOtpSecret } = require('../config/env');
const { getClientIp } = require('../utils/sanitize');

const DISPOSABLE_DOMAINS = new Set([
  'tempmail.com', 'temp-mail.org', 'temp-mail.io', 'guerrillamail.com', 'guerrillamail.net',
  'guerrillamail.org', '10minutemail.com', '10minutemail.net', 'mailinator.com', 'yopmail.com',
  'yopmail.fr', 'trashmail.com', 'trashmail.net', 'sharklasers.com', 'dispostable.com',
  'throwawaymail.com', 'getnada.com', 'burnermail.io', 'fakeinbox.com', 'tempinbox.com',
  'generator.email', 'crazymailing.com', 'mohmal.com', 'mytemp.email', 'dropmail.me'
]);

function isDisposableEmail(email) {
  if (!email || typeof email !== 'string') return false;
  const parts = email.toLowerCase().trim().split('@');
  if (parts.length !== 2) return false;
  const domain = parts[1];
  return DISPOSABLE_DOMAINS.has(domain);
}

function checkDisposableEmail(req, res, next) {
  const email = req.body && req.body.email;
  if (email && isDisposableEmail(email)) {
    return res.status(400).json({
      error: 'Temporary or disposable email addresses are not permitted. Please use a permanent email address (Gmail, Outlook, Yahoo, etc.).'
    });
  }
  next();
}

const MAX_IP_HISTORY_ENTRIES = 10000;
const ipRequestHistory = new Map();

function createIpRateLimiter({ windowMs = 60 * 60 * 1000, maxRequests = 5 } = {}) {
  setInterval(() => {
    const now = Date.now();
    for (const [ip, timestamps] of ipRequestHistory.entries()) {
      const active = timestamps.filter(t => now - t < windowMs);
      if (active.length === 0) {
        ipRequestHistory.delete(ip);
      } else {
        ipRequestHistory.set(ip, active);
      }
    }
  }, 15 * 60 * 1000).unref();

  return function (req, res, next) {
    const clientIp = getClientIp(req);
    const now = Date.now();
    const timestamps = (ipRequestHistory.get(clientIp) || []).filter(t => now - t < windowMs);

    if (timestamps.length >= maxRequests) {
      const oldest = timestamps[0];
      const retryAfterSec = Math.ceil((windowMs - (now - oldest)) / 1000);
      return res.status(429).json({
        error: `Too many verification requests from this network. Please wait ${Math.ceil(retryAfterSec / 60)} minutes before trying again.`
      });
    }

    timestamps.push(now);
    ipRequestHistory.delete(clientIp);
    ipRequestHistory.set(clientIp, timestamps);
    while (ipRequestHistory.size > MAX_IP_HISTORY_ENTRIES) {
      const oldestIp = ipRequestHistory.keys().next().value;
      if (oldestIp === undefined) break;
      ipRequestHistory.delete(oldestIp);
    }

    next();
  };
}

/**
 * Compute HMAC-SHA256 hash using configured OTP pepper secret (no weak fallback in prod).
 */
function hashWithPepper(data) {
  return crypto.createHmac('sha256', getOtpSecret()).update(String(data)).digest('hex');
}

function generateSecureToken(bytes = 32) {
  return crypto.randomBytes(bytes).toString('hex');
}

module.exports = {
  isDisposableEmail,
  checkDisposableEmail,
  createIpRateLimiter,
  hashWithPepper,
  generateSecureToken
};
