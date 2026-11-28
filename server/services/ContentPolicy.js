/**
 * Content Permission & Copyright Compliance Gate (Phase 7.1)
 *
 * Allows media resolution/streaming ONLY when either:
 *   (a) YouTube video metadata verifies a Creative Commons license, OR
 *   (b) The caller explicitly passes userPermittedConfirmed === true
 *       ("This is my own content / I have valid permission to download").
 *
 * PRIVACY: Logs ONLY { confirmed, reason, timestamp }. Never logs URLs, titles, or IPs.
 */

const PERMISSION_REQUIRED_MESSAGE =
  "You may only download content you own, have valid permission to download, or that carries a Creative Commons license. Please check 'This is my own content / I have valid permission to download'.";

function isCreativeCommonsLicense(licenseText = '', flag = false) {
  if (flag === true) return true;
  const text = String(licenseText || '').trim().toLowerCase();
  if (!text) return false;
  return text.includes('creative commons') || /\bcc[\s-]*by\b/.test(text);
}

function evaluateContentPermission({
  userPermittedConfirmed = false,
  isCreativeCommons = false,
  license = ''
} = {}) {
  const timestamp = new Date().toISOString();
  const ccVerified = isCreativeCommonsLicense(license, isCreativeCommons);

  if (ccVerified) {
    return {
      allowed: true,
      log: {
        confirmed: true,
        reason: 'creative_commons_verified',
        timestamp
      }
    };
  }

  if (userPermittedConfirmed === true) {
    return {
      allowed: true,
      log: {
        confirmed: true,
        reason: 'user_declared_permitted',
        timestamp
      }
    };
  }

  return {
    allowed: false,
    status: 403,
    message: PERMISSION_REQUIRED_MESSAGE,
    log: {
      confirmed: false,
      reason: 'permission_not_confirmed',
      timestamp
    }
  };
}

function logContentPolicyDecision(decision) {
  if (!decision || !decision.log) return;
  const { confirmed, reason, timestamp } = decision.log;
  // Strictly non-PII, URL-free audit line
  console.log('[ContentPolicy]', JSON.stringify({
    confirmed: Boolean(confirmed),
    reason: String(reason || 'unknown'),
    timestamp: String(timestamp || new Date().toISOString())
  }));
}

module.exports = {
  PERMISSION_REQUIRED_MESSAGE,
  isCreativeCommonsLicense,
  evaluateContentPermission,
  logContentPolicyDecision
};
