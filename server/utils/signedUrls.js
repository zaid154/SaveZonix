const crypto = require('crypto');
const { getStreamSecret } = require('../config/env');

function buildSignaturePayload(targetUrl, quality, expiresAt, audioUrl = '') {
  const normalizedAudio = audioUrl ? String(audioUrl) : '';
  return normalizedAudio
    ? `${targetUrl}|${normalizedAudio}|${quality}|${expiresAt}`
    : `${targetUrl}|${quality}|${expiresAt}`;
}

/**
 * Generate a signed URL token with an expiration timestamp (default: 15 minutes).
 * Binds targetUrl, optional muxed audioUrl, quality, and expiry timestamp.
 */
function signStreamUrl(targetUrl, quality, expiryMinutes = 15, audioUrl = '') {
  const expiresAt = Date.now() + expiryMinutes * 60 * 1000;
  const payload = buildSignaturePayload(targetUrl, quality, expiresAt, audioUrl);
  const signature = crypto
    .createHmac('sha256', getStreamSecret())
    .update(payload)
    .digest('hex');

  return {
    token: `${expiresAt}.${signature}`,
    expiresAt
  };
}

/**
 * Verify a signed stream token in constant time.
 */
function verifyStreamToken(targetUrl, quality, token, audioUrl = '') {
  if (!token || typeof token !== 'string') {
    return { valid: false, error: 'Missing stream signature token' };
  }

  const parts = token.split('.');
  if (parts.length !== 2) {
    return { valid: false, error: 'Malformed stream signature token' };
  }

  const [expiresAtStr, signature] = parts;
  const expiresAt = parseInt(expiresAtStr, 10);

  if (isNaN(expiresAt) || Date.now() > expiresAt) {
    return { valid: false, error: 'Stream signature token has expired' };
  }

  const payload = buildSignaturePayload(targetUrl, quality, expiresAt, audioUrl);
  const expectedSig = crypto
    .createHmac('sha256', getStreamSecret())
    .update(payload)
    .digest('hex');

  try {
    const providedBuf = Buffer.from(signature, 'hex');
    const expectedBuf = Buffer.from(expectedSig, 'hex');
    if (providedBuf.length !== expectedBuf.length || !crypto.timingSafeEqual(providedBuf, expectedBuf)) {
      return { valid: false, error: 'Invalid stream signature' };
    }
  } catch {
    return { valid: false, error: 'Invalid stream signature verification' };
  }

  return { valid: true, expiresAt };
}

module.exports = {
  signStreamUrl,
  verifyStreamToken
};
