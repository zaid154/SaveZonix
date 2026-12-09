const jwt = require('jsonwebtoken');
const mongoose = require('mongoose');
const { getJwtSecret } = require('../config/env');

const DEFAULT_CLOUD_API_BASE = 'https://savezonix.onrender.com';

function isDesktopCloudAuthEnabled() {
  return (
    process.env.DESKTOP_LOCAL === 'true' &&
    mongoose.connection.readyState !== 1 &&
    process.env.DESKTOP_CLOUD_AUTH !== 'false'
  );
}

function getCloudApiBase() {
  const raw = String(process.env.CLOUD_API_URL || DEFAULT_CLOUD_API_BASE).trim().replace(/\/+$/, '');
  try {
    const parsed = new URL(raw);
    const host = parsed.hostname.toLowerCase();
    if (
      parsed.protocol === 'https:' &&
      host !== 'localhost' &&
      !host.startsWith('127.') &&
      !host.startsWith('169.254.')
    ) {
      return parsed.origin;
    }
    if (
      process.env.NODE_ENV === 'test' &&
      parsed.protocol === 'http:' &&
      (host === '127.0.0.1' || host === 'localhost')
    ) {
      return parsed.origin;
    }
  } catch {
    // Fall back to default official origin
  }
  return DEFAULT_CLOUD_API_BASE;
}

function normalizeUserRole(user) {
  if (!user) return 'free';
  return String(user.role || user.Role || 'free').trim().toLowerCase();
}

/**
 * Wraps a cloud-verified user + cloud JWT into a locally signed HS256 JWT
 * so local Desktop requests validate cleanly without needing local MongoDB.
 */
function signDesktopCloudToken(user, cloudToken, expiresIn = '7d') {
  const payload = {
    userId: String(user.id || user._id),
    email: String(user.email || user.Email || '').toLowerCase(),
    name: String(user.name || user.FullName || 'SaveZonix User').slice(0, 80),
    role: normalizeUserRole(user),
    isVip: Boolean(user.isVip || user.IsVip),
    vipPlan: user.vipPlan || 'free',
    vipExpiresAt: user.vipExpiresAt || null,
    dailyDownloads: Number(user.dailyDownloads || 0),
    tokenVersion: 0,
    authSource: 'cloud',
    cloudToken: String(cloudToken)
  };
  return jwt.sign(payload, getJwtSecret(), { algorithm: 'HS256', expiresIn });
}

async function forwardToCloud({
  apiPath,
  method = 'POST',
  body = undefined,
  cloudToken = null,
  timeoutMs = 25000
}) {
  const baseUrl = getCloudApiBase();
  const url = `${baseUrl}${apiPath}`;
  const headers = { Accept: 'application/json' };
  if (body !== undefined && method !== 'GET' && method !== 'HEAD') {
    headers['Content-Type'] = 'application/json';
  }
  if (cloudToken) {
    headers['Authorization'] = `Bearer ${cloudToken}`;
  }

  try {
    const response = await fetch(url, {
      method,
      headers,
      body: body !== undefined && method !== 'GET' && method !== 'HEAD' ? JSON.stringify(body) : undefined,
      signal: AbortSignal.timeout(timeoutMs)
    });

    const text = await response.text();
    let data = {};
    try {
      data = text ? JSON.parse(text) : {};
    } catch {
      data = {
        success: false,
        error: `Cloud authentication returned unexpected status ${response.status}. Please try again.`
      };
    }
    return { status: response.status, data };
  } catch (err) {
    const isTimeout = err && (err.name === 'TimeoutError' || err.name === 'AbortError');
    return {
      status: 503,
      networkError: true,
      data: {
        success: false,
        error: isTimeout
          ? 'Cloud server is waking up. Please wait 10-15 seconds and try signing in again.'
          : 'Unable to reach SaveZonix cloud authentication server. Check your internet connection.'
      }
    };
  }
}

module.exports = {
  isDesktopCloudAuthEnabled,
  getCloudApiBase,
  signDesktopCloudToken,
  forwardToCloud
};
