const crypto = require('crypto');
const { getStreamSecret } = require('../config/env');

function buildSignaturePayload(targetUrl, quality, expiresAt, audioUrl = '') {
  const normalizedAudio = audioUrl ? String(audioUrl) : '';
  return normalizedAudio
    ? `${targetUrl}|${normalizedAudio}|${quality}|${expiresAt}`
    : `${targetUrl}|${quality}|${expiresAt}`;
}

function timingSafeHexMatch(providedHex, expectedHex) {
  try {
    const providedBuf = Buffer.from(String(providedHex || ''), 'hex');
    const expectedBuf = Buffer.from(String(expectedHex || ''), 'hex');
    return providedBuf.length === expectedBuf.length && providedBuf.length > 0 && crypto.timingSafeEqual(providedBuf, expectedBuf);
  } catch {
    return false;
  }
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

  if (!timingSafeHexMatch(signature, expectedSig)) {
    return { valid: false, error: 'Invalid stream signature' };
  }

  return { valid: true, expiresAt };
}

/**
 * Sign a scoped token for serving a specific completed disk download inside downloads/media/<taskId>.
 */
function signFileDownloadToken(taskId, fileName, ownerId = '', expiryMinutes = 120) {
  const expiresAt = Date.now() + expiryMinutes * 60 * 1000;
  const ownerB64 = Buffer.from(String(ownerId || ''), 'utf8').toString('base64url');
  const payload = `file|${taskId}|${fileName}|${ownerB64}|${expiresAt}`;
  const signature = crypto.createHmac('sha256', getStreamSecret()).update(payload).digest('hex');
  return `${expiresAt}.${ownerB64}.${signature}`;
}

function verifyFileDownloadToken(taskId, fileName, token) {
  if (!token || typeof token !== 'string') {
    return { valid: false, error: 'Missing file download token' };
  }
  const parts = token.split('.');
  if (parts.length !== 3) {
    return { valid: false, error: 'Malformed file download token' };
  }
  const [expiresAtStr, ownerB64, signature] = parts;
  const expiresAt = parseInt(expiresAtStr, 10);
  if (isNaN(expiresAt) || Date.now() > expiresAt) {
    return { valid: false, error: 'File download token has expired' };
  }
  const payload = `file|${taskId}|${fileName}|${ownerB64}|${expiresAt}`;
  const expectedSig = crypto.createHmac('sha256', getStreamSecret()).update(payload).digest('hex');
  if (!timingSafeHexMatch(signature, expectedSig)) {
    return { valid: false, error: 'Invalid file download signature' };
  }
  let ownerId = '';
  try {
    ownerId = Buffer.from(ownerB64, 'base64url').toString('utf8');
  } catch {
    return { valid: false, error: 'Malformed owner metadata in token' };
  }
  return { valid: true, expiresAt, ownerId };
}

/**
 * Sign a scoped token authorizing a Socket.IO client to join a task progress room.
 */
function signTaskRoomToken(taskId, ownerId = '', expiryMinutes = 120) {
  const expiresAt = Date.now() + expiryMinutes * 60 * 1000;
  const ownerB64 = Buffer.from(String(ownerId || ''), 'utf8').toString('base64url');
  const payload = `taskroom|${taskId}|${ownerB64}|${expiresAt}`;
  const signature = crypto.createHmac('sha256', getStreamSecret()).update(payload).digest('hex');
  return `${expiresAt}.${ownerB64}.${signature}`;
}

function verifyTaskRoomToken(taskId, token) {
  if (!taskId || !token || typeof token !== 'string') {
    return { valid: false, error: 'Missing task authorization token' };
  }
  const parts = token.split('.');
  if (parts.length !== 3) {
    return { valid: false, error: 'Malformed task authorization token' };
  }
  const [expiresAtStr, ownerB64, signature] = parts;
  const expiresAt = parseInt(expiresAtStr, 10);
  if (isNaN(expiresAt) || Date.now() > expiresAt) {
    return { valid: false, error: 'Task authorization token expired' };
  }
  const payload = `taskroom|${taskId}|${ownerB64}|${expiresAt}`;
  const expectedSig = crypto.createHmac('sha256', getStreamSecret()).update(payload).digest('hex');
  if (!timingSafeHexMatch(signature, expectedSig)) {
    return { valid: false, error: 'Invalid task authorization token' };
  }
  let ownerId = '';
  try {
    ownerId = Buffer.from(ownerB64, 'base64url').toString('utf8');
  } catch {
    return { valid: false, error: 'Invalid task room metadata' };
  }
  return { valid: true, expiresAt, ownerId };
}

module.exports = {
  signStreamUrl,
  verifyStreamToken,
  signFileDownloadToken,
  verifyFileDownloadToken,
  signTaskRoomToken,
  verifyTaskRoomToken
};
