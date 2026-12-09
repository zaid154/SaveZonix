const jwt = require('jsonwebtoken');
const mongoose = require('mongoose');
const User = require('../models/User');
const { getJwtSecret, getAdminKey, isProduction, isPrivateMode, timingSafeEqualStr } = require('../config/env');
const { isDesktopCloudAuthEnabled } = require('../utils/cloudAuthBridge');
const { getClientIp } = require('../utils/sanitize');
const {
  isAdminKeyRateLimited,
  recordInvalidAdminKeyAttempt,
  clearAdminKeyFailures
} = require('./rateLimiter');

const AUTH_COOKIE_NAME = 'savezonix_token';

/**
 * Parse a specific cookie from req.cookies or raw req.headers.cookie (no external cookie-parser needed).
 */
function parseCookie(req, name) {
  if (req.cookies && typeof req.cookies[name] === 'string') {
    return req.cookies[name];
  }
  const cookieHeader = req.headers?.cookie;
  if (!cookieHeader || typeof cookieHeader !== 'string') {
    return null;
  }
  const pairs = cookieHeader.split(';');
  for (const pair of pairs) {
    const idx = pair.indexOf('=');
    if (idx === -1) continue;
    const key = pair.slice(0, idx).trim();
    if (key === name) {
      try {
        return decodeURIComponent(pair.slice(idx + 1).trim());
      } catch {
        return pair.slice(idx + 1).trim();
      }
    }
  }
  return null;
}

// getClientIp imported from ../utils/sanitize to avoid circular dependency with rateLimiter

function getUserRole(user) {
  if (!user) return 'guest';
  return String(user.role || user.Role || 'free').trim().toLowerCase();
}

function isUserActive(user) {
  if (!user) return false;
  if (user.isBanned === true) return false;
  if (user.isActive === false || user.IsActive === false) return false;
  return true;
}

function extractBearerOrCookieToken(req) {
  const authHeader = req.headers['authorization'];
  if (authHeader && typeof authHeader === 'string') {
    const parts = authHeader.trim().split(/\s+/);
    if (parts.length === 2 && /^Bearer$/i.test(parts[0]) && parts[1]) {
      return parts[1];
    }
  }
  const cookieToken = parseCookie(req, AUTH_COOKIE_NAME);
  if (cookieToken) {
    return cookieToken;
  }
  return null;
}

function signUserToken(user, expiresIn = '7d') {
  const payload = {
    userId: String(user._id),
    email: user.email || user.Email,
    role: getUserRole(user),
    isVip: Boolean(user.isVip),
    tokenVersion: user.tokenVersion ?? 0
  };
  return jwt.sign(payload, getJwtSecret(), { algorithm: 'HS256', expiresIn });
}

function setAuthCookie(res, token) {
  if (!res || !token) return;
  const useCrossSiteCookie = isProduction() && process.env.DESKTOP_LOCAL !== 'true';
  res.cookie(AUTH_COOKIE_NAME, token, {
    httpOnly: true,
    sameSite: useCrossSiteCookie ? 'none' : 'lax',
    secure: useCrossSiteCookie,
    path: '/',
    maxAge: 7 * 24 * 60 * 60 * 1000
  });
}

function clearAuthCookie(res) {
  if (!res) return;
  const useCrossSiteCookie = isProduction() && process.env.DESKTOP_LOCAL !== 'true';
  res.clearCookie(AUTH_COOKIE_NAME, {
    httpOnly: true,
    sameSite: useCrossSiteCookie ? 'none' : 'lax',
    secure: useCrossSiteCookie,
    path: '/'
  });
}

async function resolveVerifiedUserFromToken(token) {
  const decoded = jwt.verify(token, getJwtSecret(), { algorithms: ['HS256'] });
  if (!decoded || !decoded.userId || !mongoose.Types.ObjectId.isValid(decoded.userId)) {
    return { error: 'Invalid authentication token.', status: 403 };
  }

  if (mongoose.connection.readyState !== 1) {
    if (
      isDesktopCloudAuthEnabled() &&
      decoded.authSource === 'cloud' &&
      typeof decoded.cloudToken === 'string' &&
      decoded.cloudToken.length > 20
    ) {
      const normalizedRole = getUserRole(decoded);
      return {
        user: {
          _id: decoded.userId,
          id: decoded.userId,
          name: decoded.name || 'SaveZonix User',
          email: String(decoded.email || '').toLowerCase(),
          role: normalizedRole,
          isVip: Boolean(decoded.isVip),
          vipPlan: decoded.vipPlan || 'free',
          vipExpiresAt: decoded.vipExpiresAt || null,
          dailyDownloads: Number(decoded.dailyDownloads || 0),
          isActive: true,
          isBanned: false
        },
        decoded: {
          userId: String(decoded.userId),
          email: String(decoded.email || '').toLowerCase(),
          role: normalizedRole,
          isVip: Boolean(decoded.isVip),
          tokenVersion: decoded.tokenVersion ?? 0,
          authSource: 'cloud',
          cloudToken: decoded.cloudToken
        }
      };
    }
    return { error: 'Authentication service temporarily unavailable.', status: 503 };
  }

  const user = await User.findById(decoded.userId);
  if (!user) {
    return { error: 'Account no longer exists.', status: 401 };
  }

  const currentVersion = user.tokenVersion ?? 0;
  const tokenVersion = decoded.tokenVersion ?? 0;
  if (tokenVersion !== currentVersion) {
    return { error: 'Session expired due to security update. Please sign in again.', status: 401 };
  }

  if (user.isBanned) {
    return { error: user.bannedReason || 'This account has been banned.', status: 403, code: 'ACCOUNT_BANNED' };
  }
  if (user.isActive === false || user.IsActive === false) {
    return { error: 'This account has been suspended.', status: 403, code: 'ACCOUNT_SUSPENDED' };
  }

  return {
    user,
    decoded: {
      userId: String(user._id),
      email: (user.email || user.Email || '').toLowerCase(),
      role: getUserRole(user),
      isVip: Boolean(user.isVip),
      tokenVersion: currentVersion
    }
  };
}

/**
 * Strict JWT/cookie authentication middleware for user routes.
 */
async function authenticateToken(req, res, next) {
  const token = extractBearerOrCookieToken(req);
  if (!token) {
    return res.status(401).json({ success: false, error: 'Authentication required' });
  }

  try {
    const result = await resolveVerifiedUserFromToken(token);
    if (result.error) {
      return res.status(result.status).json({
        success: false,
        code: result.code || undefined,
        error: result.error
      });
    }
    req.user = result.decoded;
    req.userDoc = result.user;
    return next();
  } catch {
    return res.status(403).json({ success: false, error: 'Invalid or expired token' });
  }
}

/**
 * Optional auth middleware: attaches verified user if valid token exists, never rejects missing tokens.
 * Sets req.authError if a valid token belongs to a banned/suspended user.
 */
async function optionalAuth(req, res, next) {
  const token = extractBearerOrCookieToken(req);
  req.user = null;
  req.userDoc = null;
  req.authError = null;
  if (!token) return next();

  try {
    const result = await resolveVerifiedUserFromToken(token);
    if (result.error) {
      if (result.status === 403 && (result.code === 'ACCOUNT_BANNED' || result.code === 'ACCOUNT_SUSPENDED')) {
        req.authError = result;
      }
      return next();
    }
    req.user = result.decoded;
    req.userDoc = result.user;
  } catch {
    // Ignore expired/invalid tokens on optional auth routes
  }
  return next();
}

/**
 * In PRIVATE_MODE=true, blocks unauthenticated guest calls while allowing normal public flow when PRIVATE_MODE=false.
 */
async function requireAuthInPrivateMode(req, res, next) {
  if (!isPrivateMode()) {
    return next();
  }
  const token = extractBearerOrCookieToken(req);
  if (!token) {
    return res.status(403).json({
      success: false,
      code: 'PRIVATE_MODE',
      error: 'This is a private project. Please sign in.',
      message: 'This is a private project. Please sign in.'
    });
  }
  try {
    const result = await resolveVerifiedUserFromToken(token);
    if (result.error) {
      return res.status(result.status).json({
        success: false,
        code: result.code || undefined,
        error: result.error,
        message: result.error
      });
    }
    req.user = result.decoded;
    req.userDoc = result.user;
    return next();
  } catch {
    return res.status(403).json({
      success: false,
      code: 'PRIVATE_MODE',
      error: 'This is a private project. Invalid or expired session.',
      message: 'This is a private project. Invalid or expired session.'
    });
  }
}

/**
 * Strict Admin authorization middleware: requires DB-backed Admin JWT OR configured strong process.env.ADMIN_KEY.
 */
async function adminAuth(req, res, next) {
  const configuredAdminKey = getAdminKey();
  const providedKey = typeof req.headers['x-admin-key'] === 'string' ? req.headers['x-admin-key'].trim() : '';

  if (providedKey) {
    const clientIp = getClientIp(req);
    const limitStatus = await isAdminKeyRateLimited(clientIp).catch(() => ({ blocked: false }));
    if (limitStatus.blocked) {
      return res.status(429).json({
        success: false,
        code: 'RATE_LIMIT_EXCEEDED',
        message: 'Too many invalid admin key attempts. Please wait 15 minutes before retrying.'
      });
    }

    if (configuredAdminKey && timingSafeEqualStr(providedKey, configuredAdminKey)) {
      clearAdminKeyFailures(clientIp).catch(() => {});
      req.admin = { role: 'admin', authMethod: 'admin_key' };
      return next();
    }

    await recordInvalidAdminKeyAttempt(clientIp).catch(() => {});
    return res.status(403).json({
      success: false,
      message: configuredAdminKey ? 'Forbidden: Invalid admin key.' : 'Forbidden: Admin API key authentication is disabled.'
    });
  }

  const token = extractBearerOrCookieToken(req);
  if (!token) {
    return res.status(401).json({ success: false, message: 'Unauthorized: Admin credentials missing.' });
  }

  try {
    const result = await resolveVerifiedUserFromToken(token);
    if (result.error) {
      return res.status(result.status).json({ success: false, message: result.error });
    }
    if (result.decoded.role !== 'admin') {
      return res.status(403).json({ success: false, message: 'Forbidden: Admin role required.' });
    }
    req.user = result.decoded;
    req.userDoc = result.user;
    req.admin = result.user;
    return next();
  } catch {
    return res.status(403).json({ success: false, message: 'Unauthorized: Invalid or expired Admin session.' });
  }
}

module.exports = {
  AUTH_COOKIE_NAME,
  parseCookie,
  getClientIp,
  getUserRole,
  isUserActive,
  extractBearerOrCookieToken,
  signUserToken,
  setAuthCookie,
  clearAuthCookie,
  resolveVerifiedUserFromToken,
  authenticateToken,
  optionalAuth,
  requireAuthInPrivateMode,
  adminAuth
};
