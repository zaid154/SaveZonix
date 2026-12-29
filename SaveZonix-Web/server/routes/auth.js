const express = require('express');
const crypto = require('crypto');
const bcrypt = require('bcryptjs');
const mongoose = require('mongoose');
const User = require('../models/User');
const Plan = require('../models/Plan');
const UsageLog = require('../models/UsageLog');
const DownloadHistory = require('../models/DownloadHistory');
const Payment = require('../models/Payment');
const Feedback = require('../models/Feedback');
const OtpToken = require('../models/OtpToken');
const EmailLog = require('../models/EmailLog');
const { getMidnightIST, getNextMidnightIST } = require('../middleware/enforceDownloadLimits');
const { checkUserSubscription } = require('../services/subscriptionService');
const {
  generateOtp,
  sendOtpEmail,
  sendSecurityAlertEmail
} = require('../services/emailService');
const {
  checkDisposableEmail,
  createIpRateLimiter,
  hashWithPepper,
  generateSecureToken
} = require('../middleware/securityMiddleware');
const {
  authenticateToken,
  optionalAuth,
  adminAuth,
  getClientIp,
  getUserRole,
  isUserActive,
  signUserToken,
  setAuthCookie,
  clearAuthCookie
} = require('../middleware/auth');
const { authLimiter, otpVerifyLimiter, checkAndTriggerCooldown } = require('../middleware/rateLimiter');
const {
  validateBody,
  sendRegisterOtpSchema,
  verifyOtpSchema,
  magicVerifySchema,
  sendResetOtpSchema,
  verifyResetOtpSchema,
  loginSchema,
  changePasswordSchema,
  googleAuthSchema,
  updateProfileSchema,
  deleteAccountSchema
} = require('../middleware/validate');
const { timingSafeEqualStr, isPrivateMode, isEmailAllowedInPrivateMode, CURRENT_POLICY_VERSION } = require('../config/env');
const { hashIpAddress, minimizeUserAgent } = require('../utils/sanitize');
const { publicCache, adminCache, ResilientCache } = require('../utils/cache');
const {
  isDesktopCloudAuthEnabled,
  signDesktopCloudToken,
  forwardToCloud
} = require('../utils/cloudAuthBridge');

const router = express.Router();

async function proxyCloudAuthEndpoint(apiPath, req, res, {
  method = 'POST',
  issueSession = false,
  useCloudBearer = false,
  expiresIn = '7d',
  offlineFallback = null
} = {}) {
  const cloudToken = useCloudBearer ? (req.user?.cloudToken || null) : null;
  const result = await forwardToCloud({
    apiPath,
    method,
    body: (method === 'GET' || method === 'HEAD') ? undefined : req.body,
    cloudToken
  });

  if (result.networkError && typeof offlineFallback === 'function') {
    return offlineFallback(result);
  }

  const data = { ...(result.data || {}) };
  const sessionUser = data.user || req.userDoc;
  if (result.status >= 200 && result.status < 300 && issueSession && data.token && sessionUser) {
    const localToken = signDesktopCloudToken(sessionUser, data.token, expiresIn);
    setAuthCookie(res, localToken);
    data.token = localToken;
  }

  if ((result.status === 401 || result.status === 403 || result.status === 404) && useCloudBearer) {
    clearAuthCookie(res);
  }

  return res.status(result.status).json(data);
}

const googleCertsCache = new ResilientCache({
  name: 'google-jwks',
  maxEntries: 5,
  defaultTtlMs: 3600 * 1000,
  defaultStaleTtlMs: 3000 * 1000,
  jitterRatio: 0.1
});

async function getGoogleJwksKeys(forceRefresh = false) {
  if (forceRefresh) googleCertsCache.clear();
  return googleCertsCache.getOrLoad(
    'google:v3:certs',
    async () => {
      const res = await fetch('https://www.googleapis.com/oauth2/v3/certs', {
        signal: AbortSignal.timeout(5000)
      });
      if (!res.ok) throw new Error('Failed to fetch Google JWKS certificates');
      const data = await res.json();
      if (!data || !Array.isArray(data.keys)) throw new Error('Invalid Google JWKS payload');
      return data.keys;
    },
    { skipCacheIf: (v) => !Array.isArray(v) || v.length === 0 }
  );
}

/**
 * Cryptographically verifies a Google OAuth ID Token locally against Google's JWKS RS256 keys,
 * enforcing strict iss, aud, exp, nbf, and email_verified claims without exposing id_token in GET URLs.
 */
async function verifyGoogleIdToken(rawIdToken, expectedClientId, jwksOverride = null) {
  const parts = String(rawIdToken || '').trim().split('.');
  if (parts.length !== 3) {
    throw new Error('Malformed Google ID token.');
  }
  const [headerB64, payloadB64, sigB64] = parts;
  let header;
  let payload;
  try {
    header = JSON.parse(Buffer.from(headerB64, 'base64url').toString('utf8'));
    payload = JSON.parse(Buffer.from(payloadB64, 'base64url').toString('utf8'));
  } catch {
    throw new Error('Invalid Google ID token encoding.');
  }

  if (header?.alg !== 'RS256' || !header?.kid) {
    throw new Error('Unsupported Google ID token algorithm or missing key id.');
  }

  let keys = Array.isArray(jwksOverride) ? jwksOverride : await getGoogleJwksKeys(false);
  let jwk = keys.find((k) => k && k.kid === header.kid);
  if (!jwk && !jwksOverride) {
    keys = await getGoogleJwksKeys(true);
    jwk = keys.find((k) => k && k.kid === header.kid);
  }
  if (!jwk) {
    throw new Error('Google signing certificate not found.');
  }

  const publicKey = crypto.createPublicKey({ key: jwk, format: 'jwk' });
  const verifier = crypto.createVerify('RSA-SHA256');
  verifier.update(`${headerB64}.${payloadB64}`);
  verifier.end();

  const signatureOk = verifier.verify(publicKey, Buffer.from(sigB64, 'base64url'));
  if (!signatureOk) {
    throw new Error('Invalid Google token signature.');
  }

  if (!expectedClientId || payload.aud !== expectedClientId) {
    throw new Error('Google token audience mismatch.');
  }
  if (payload.iss !== 'https://accounts.google.com' && payload.iss !== 'accounts.google.com') {
    throw new Error('Invalid Google token issuer.');
  }

  const nowSec = Math.floor(Date.now() / 1000);
  if (payload.exp && nowSec > Number(payload.exp) + 60) {
    throw new Error('Google authentication token has expired.');
  }
  if (payload.nbf && nowSec + 60 < Number(payload.nbf)) {
    throw new Error('Google authentication token not yet valid.');
  }

  const emailVerified = payload.email_verified === true || payload.email_verified === 'true';
  if (!emailVerified || !payload.email) {
    throw new Error('Verified Google email required.');
  }

  return payload;
}

const otpRateLimiter = createIpRateLimiter({
  windowMs: 60 * 60 * 1000,
  maxRequests: 10
});

function getClientMeta(req) {
  return {
    ip: hashIpAddress(getClientIp(req)),
    userAgent: minimizeUserAgent(req.headers['user-agent']) || 'Browser'
  };
}

/**
 * Determine safe, allowlisted frontend base URL (prevents Host/Origin/Referer reset-link phishing poisoning).
 */
function getFrontendUrl(req) {
  const allowedOrigins = new Set([
    'https://savezonix-pro.vercel.app',
    ...(process.env.FRONTEND_URL ? process.env.FRONTEND_URL.split(',').map((s) => s.trim().replace(/\/+$/, '')) : []),
    ...(process.env.CLIENT_URL ? process.env.CLIENT_URL.split(',').map((s) => s.trim().replace(/\/+$/, '')) : [])
  ]);

  if (process.env.NODE_ENV !== 'production') {
    allowedOrigins.add('http://localhost:5173');
    allowedOrigins.add('http://127.0.0.1:5173');
    allowedOrigins.add('http://localhost:3000');
  }

  const origin = req.headers['origin'];
  if (typeof origin === 'string') {
    const cleanOrigin = origin.trim().replace(/\/+$/, '');
    if (allowedOrigins.has(cleanOrigin)) {
      return cleanOrigin;
    }
  }

  return (process.env.FRONTEND_URL || 'https://savezonix-pro.vercel.app').split(',')[0].trim().replace(/\/+$/, '');
}

async function getFreePlanCached() {
  return publicCache.getOrLoad(
    'plan:slug:free',
    () => Plan.findOne({ slug: 'free' }).lean(),
    { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
  );
}

// ─────────────────────────────────────────────────────────────
// Step 1: Send Registration OTP & 1-Click Magic Link
// ─────────────────────────────────────────────────────────────
router.post(
  '/send-register-otp',
  otpRateLimiter,
  validateBody(sendRegisterOtpSchema),
  checkDisposableEmail,
  async (req, res) => {
    try {
      if (mongoose.connection.readyState !== 1) {
        if (isDesktopCloudAuthEnabled()) {
          return proxyCloudAuthEndpoint('/api/auth/send-register-otp', req, res);
        }
        return res.status(503).json({
          error: 'Authentication database is disconnected. On local Desktop mode you can download directly without signing in, or configure MONGO_URI.'
        });
      }
      const { name, email, password, ageAndTermsAccepted, marketingOptIn } = req.body;
      const normalizedEmail = email.toLowerCase().trim();

      // Check Private Mode before account existence lookup to prevent account enumeration
      if (isPrivateMode() && !isEmailAllowedInPrivateMode(normalizedEmail)) {
        return res.status(403).json({ success: false, error: 'This is a private project.' });
      }

      const existing = await User.findOne({
        $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
      });
      if (existing) {
        return res.status(400).json({ error: 'An account with this email already exists.' });
      }

      const existingOtp = await OtpToken.findOne({ email: normalizedEmail, type: 'register' });
      if (existingOtp && existingOtp.lastSentAt) {
        const elapsedMs = Date.now() - new Date(existingOtp.lastSentAt).getTime();
        if (elapsedMs < 60000) {
          const remainingSec = Math.ceil((60000 - elapsedMs) / 1000);
          return res.status(429).json({
            error: `Please wait ${remainingSec} seconds before requesting another code.`
          });
        }
      }

      const otp = generateOtp();
      const magicToken = generateSecureToken(32);
      const otpHash = hashWithPepper(otp);
      const magicTokenHash = hashWithPepper(magicToken);

      const salt = await bcrypt.genSalt(10);
      const hashedPassword = await bcrypt.hash(password, salt);

      await OtpToken.findOneAndUpdate(
        { email: normalizedEmail, type: 'register' },
        {
          email: normalizedEmail,
          otpHash,
          magicTokenHash,
          resetGrantHash: null,
          used: false,
          type: 'register',
          tempData: {
            name: name.trim(),
            password: hashedPassword,
            ageAndTermsAccepted: Boolean(ageAndTermsAccepted),
            marketingOptIn: Boolean(marketingOptIn),
            consentPolicyVersion: CURRENT_POLICY_VERSION,
            consentAcceptedAt: new Date()
          },
          attempts: 0,
          lastSentAt: new Date(),
          createdAt: new Date()
        },
        { upsert: true, new: true }
      );

      const frontendUrl = getFrontendUrl(req);
      const magicLink = `${frontendUrl}/?verify_email=${encodeURIComponent(normalizedEmail)}&verify_token=${magicToken}`;

      try {
        await sendOtpEmail(normalizedEmail, otp, 'register', magicLink);
      } catch (mailErr) {
        console.error('[OTP Register Error] Mail dispatch failed:', mailErr.message);
        return res.status(503).json({
          error: 'Failed to send verification email. Please check your email address or try again in a moment.'
        });
      }

      return res.json({
        success: true,
        message: `Verification code sent to ${normalizedEmail}. Valid for 10 minutes.`
      });
    } catch (err) {
      console.error('[OTP Register Error]', err.message);
      return res.status(500).json({ error: 'Failed to send verification email. Please try again.' });
    }
  }
);

// ─────────────────────────────────────────────────────────────
// Step 2: Verify Registration OTP & Activate User
// ─────────────────────────────────────────────────────────────
router.post('/verify-register-otp', otpVerifyLimiter, validateBody(verifyOtpSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/verify-register-otp', req, res, { issueSession: true });
      }
      return res.status(503).json({ error: 'Authentication service temporarily unavailable.' });
    }
    const normalizedEmail = req.body.email.toLowerCase().trim();
    const otp = req.body.otp.trim();

    const record = await OtpToken.findOne({ email: normalizedEmail, type: 'register', used: { $ne: true } });
    if (!record) {
      return res.status(400).json({
        error: 'No pending verification found or code has expired. Please register again.'
      });
    }

    if (record.attempts >= 5) {
      await OtpToken.deleteOne({ _id: record._id });
      return res.status(400).json({
        error: 'Too many incorrect attempts. For security, this verification code has been cancelled. Please request a new one.'
      });
    }

    const inputHash = hashWithPepper(otp);
    if (!timingSafeEqualStr(inputHash, record.otpHash)) {
      record.attempts = (record.attempts || 0) + 1;
      await record.save();
      const remaining = 5 - record.attempts;
      return res.status(400).json({
        error: `Invalid verification code. ${remaining} attempt(s) remaining.`
      });
    }

    const consumed = await OtpToken.findOneAndDelete({ _id: record._id });
    if (!consumed) {
      return res.status(400).json({ error: 'Verification code already used or expired.' });
    }

    const duplicate = await User.findOne({
      $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
    });
    if (duplicate) {
      return res.status(400).json({ error: 'An account with this email already exists.' });
    }

    if (isPrivateMode() && !isEmailAllowedInPrivateMode(normalizedEmail)) {
      return res.status(403).json({ success: false, error: 'This is a private project.' });
    }

    const freePlan = await getFreePlanCached();
    const newUser = new User({
      name: consumed.tempData?.name || 'User',
      FullName: consumed.tempData?.name || 'User',
      email: normalizedEmail,
      Email: normalizedEmail,
      password: consumed.tempData?.password,
      role: 'free',
      planId: freePlan ? freePlan._id : null,
      planSlug: 'free',
      isActive: true,
      isVip: false,
      tokenVersion: 0,
      consentAccepted: Boolean(consumed.tempData?.ageAndTermsAccepted),
      isAdultDeclared: Boolean(consumed.tempData?.ageAndTermsAccepted),
      consentAcceptedAt: consumed.tempData?.consentAcceptedAt || new Date(),
      consentPolicyVersion: consumed.tempData?.consentPolicyVersion || CURRENT_POLICY_VERSION,
      marketingOptIn: Boolean(consumed.tempData?.marketingOptIn),
      marketingOptInAt: consumed.tempData?.marketingOptIn ? new Date() : null
    });
    await newUser.save();
    adminCache.invalidate('admin:stats');

    const token = signUserToken(newUser, '7d');
    setAuthCookie(res, token);

    return res.status(201).json({
      success: true,
      message: 'Account verified and activated successfully!',
      token,
      user: {
        id: newUser._id,
        name: newUser.name,
        email: newUser.email,
        isVip: newUser.isVip,
        role: newUser.role,
        dailyDownloads: newUser.dailyDownloads || 0
      }
    });
  } catch (err) {
    console.error('[Verify Register Error]', err.message);
    return res.status(500).json({ error: 'Verification failed.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Step 3: 1-Click Magic Link Verification Handler
// ─────────────────────────────────────────────────────────────
router.post('/magic-verify', otpVerifyLimiter, validateBody(magicVerifySchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/magic-verify', req, res, { issueSession: true });
      }
      return res.status(503).json({ error: 'Authentication service temporarily unavailable.' });
    }
    const normalizedEmail = req.body.email.toLowerCase().trim();
    const tokenInput = req.body.token.trim();

    const filter = { email: normalizedEmail, used: { $ne: true } };
    if (req.body.type) filter.type = req.body.type;

    const record = await OtpToken.findOne(filter);
    if (!record || !record.magicTokenHash) {
      return res.status(400).json({
        error: 'Verification link is invalid or has expired. Please request a new code.'
      });
    }

    const inputHash = hashWithPepper(tokenInput);
    if (!timingSafeEqualStr(inputHash, record.magicTokenHash)) {
      return res.status(400).json({ error: 'Invalid verification link.' });
    }

    if (record.type === 'register') {
      if (isPrivateMode() && !isEmailAllowedInPrivateMode(normalizedEmail)) {
        return res.status(403).json({ success: false, error: 'This is a private project.' });
      }

      const consumed = await OtpToken.findOneAndDelete({ _id: record._id });
      if (!consumed) {
        return res.status(400).json({ error: 'Verification link already used or expired.' });
      }

      const duplicate = await User.findOne({
        $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
      });
      if (duplicate) {
        return res.status(400).json({ error: 'An account with this email already exists.' });
      }

      const freePlan = await getFreePlanCached();
      const newUser = new User({
        name: consumed.tempData?.name || 'User',
        FullName: consumed.tempData?.name || 'User',
        email: normalizedEmail,
        Email: normalizedEmail,
        password: consumed.tempData?.password,
        role: 'free',
        planId: freePlan ? freePlan._id : null,
        planSlug: 'free',
        isActive: true,
        isVip: false,
        tokenVersion: 0,
        consentAccepted: Boolean(consumed.tempData?.ageAndTermsAccepted),
        isAdultDeclared: Boolean(consumed.tempData?.ageAndTermsAccepted),
        consentAcceptedAt: consumed.tempData?.consentAcceptedAt || new Date(),
        consentPolicyVersion: consumed.tempData?.consentPolicyVersion || CURRENT_POLICY_VERSION,
        marketingOptIn: Boolean(consumed.tempData?.marketingOptIn),
        marketingOptInAt: consumed.tempData?.marketingOptIn ? new Date() : null
      });
      await newUser.save();
      adminCache.invalidate('admin:stats');

      const jwtToken = signUserToken(newUser, '7d');
      setAuthCookie(res, jwtToken);

      return res.json({
        success: true,
        type: 'register',
        message: 'Account verified via Magic Link!',
        token: jwtToken,
        user: {
          id: newUser._id,
          name: newUser.name,
          email: newUser.email,
          isVip: newUser.isVip,
          role: newUser.role
        }
      });
    } else if (record.type === 'reset') {
      // Rotate URL token to a short-lived single-use resetGrantToken so URL replay fails
      const resetGrantToken = generateSecureToken(32);
      record.resetGrantHash = hashWithPepper(resetGrantToken);
      record.magicTokenHash = null;
      await record.save();

      return res.json({
        success: true,
        type: 'reset',
        canReset: true,
        resetGrantToken,
        email: normalizedEmail,
        message: 'Reset link verified. You may now enter your new password.'
      });
    }

    return res.status(400).json({ error: 'Unknown verification action.' });
  } catch (err) {
    console.error('[Magic Verify Error]', err.message);
    return res.status(500).json({ error: 'Magic link verification failed.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Step 4: Send Password Reset OTP & Magic Link
// ─────────────────────────────────────────────────────────────
router.post('/send-reset-otp', otpRateLimiter, validateBody(sendResetOtpSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/send-reset-otp', req, res);
      }
      return res.status(503).json({
        error: 'Authentication database is disconnected. On local Desktop mode you can download directly without signing in, or configure MONGO_URI.'
      });
    }
    const normalizedEmail = req.body.email.toLowerCase().trim();
    const genericMsg = `If ${normalizedEmail} is registered, a password reset code has been sent.`;

    // Enforce identical 60s cooldown for both registered & unregistered emails to prevent enumeration
    const emailCooldownKey = crypto.createHash('sha256').update(normalizedEmail).digest('hex').slice(0, 24);
    const cooldownState = await checkAndTriggerCooldown(`reset:${emailCooldownKey}`, 60000);
    if (cooldownState.active) {
      return res.status(429).json({
        error: `Please wait ${cooldownState.remainingSec} seconds before requesting another reset code.`
      });
    }

    const user = await User.findOne({
      $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
    });

    if (!user || !isUserActive(user)) {
      return res.json({ success: true, message: genericMsg });
    }

    const otp = generateOtp();
    const magicToken = generateSecureToken(32);
    const otpHash = hashWithPepper(otp);
    const magicTokenHash = hashWithPepper(magicToken);

    await OtpToken.findOneAndUpdate(
      { email: normalizedEmail, type: 'reset' },
      {
        email: normalizedEmail,
        otpHash,
        magicTokenHash,
        resetGrantHash: null,
        used: false,
        type: 'reset',
        attempts: 0,
        lastSentAt: new Date(),
        createdAt: new Date()
      },
      { upsert: true, new: true }
    );

    const frontendUrl = getFrontendUrl(req);
    const magicLink = `${frontendUrl}/?reset_email=${encodeURIComponent(normalizedEmail)}&reset_token=${magicToken}`;

    try {
      await sendOtpEmail(normalizedEmail, otp, 'reset', magicLink);
    } catch (mailErr) {
      console.error('[Send Reset OTP Error] Mail dispatch failed:', mailErr.message);
      // Do not reveal user existence via mail error status code
      return res.json({ success: true, message: genericMsg });
    }

    return res.json({ success: true, message: genericMsg });
  } catch (err) {
    console.error('[Send Reset OTP Error]', err.message);
    return res.status(500).json({ error: 'Failed to process password reset request.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Step 5: Verify Reset OTP & Update Password + Revoke Prior Tokens
// ─────────────────────────────────────────────────────────────
router.post('/verify-reset-otp', otpVerifyLimiter, validateBody(verifyResetOtpSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/verify-reset-otp', req, res, { issueSession: true });
      }
      return res.status(503).json({ error: 'Authentication service temporarily unavailable.' });
    }
    const normalizedEmail = req.body.email.toLowerCase().trim();
    const { otp, magicToken, resetGrantToken, newPassword } = req.body;

    const record = await OtpToken.findOne({ email: normalizedEmail, type: 'reset', used: { $ne: true } });
    if (!record) {
      return res.status(400).json({
        error: 'No active reset request found or code has expired. Please request a new code.'
      });
    }

    if (record.attempts >= 5) {
      await OtpToken.deleteOne({ _id: record._id });
      return res.status(400).json({
        error: 'Too many incorrect attempts. This reset code has been cancelled for security.'
      });
    }

    let isMatch = false;
    const providedToken = (resetGrantToken || magicToken || '').trim();
    if (providedToken) {
      const providedHash = hashWithPepper(providedToken);
      if (record.resetGrantHash && timingSafeEqualStr(providedHash, record.resetGrantHash)) {
        isMatch = true;
      } else if (record.magicTokenHash && timingSafeEqualStr(providedHash, record.magicTokenHash)) {
        isMatch = true;
      }
    } else if (otp) {
      const otpHashInput = hashWithPepper(String(otp).trim());
      if (timingSafeEqualStr(otpHashInput, record.otpHash)) {
        isMatch = true;
      }
    }

    if (!isMatch) {
      record.attempts = (record.attempts || 0) + 1;
      await record.save();
      const remaining = 5 - record.attempts;
      return res.status(400).json({
        error: `Invalid verification code. ${remaining} attempt(s) remaining.`
      });
    }

    // Consume reset token atomically before updating password (enforces strict single-use)
    const consumed = await OtpToken.findOneAndDelete({ _id: record._id });
    if (!consumed) {
      return res.status(400).json({ error: 'Reset token already used or expired.' });
    }

    const targetUser = await User.findOne({
      $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
    });
    if (!targetUser) {
      return res.status(404).json({ error: 'User account not found.' });
    }
    if (!isUserActive(targetUser)) {
      return res.status(403).json({ error: 'This account is suspended or banned.' });
    }

    const salt = await bcrypt.genSalt(10);
    const hashedPassword = await bcrypt.hash(newPassword, salt);

    targetUser.password = hashedPassword;
    targetUser.PasswordHash = undefined;
    targetUser.passwordHash = undefined;
    targetUser.passwordChangedAt = new Date();
    targetUser.tokenVersion = (targetUser.tokenVersion ?? 0) + 1;
    await targetUser.save();

    const clientMeta = getClientMeta(req);
    sendSecurityAlertEmail(targetUser.email, 'Password Reset Completed', clientMeta).catch(() => {});

    const token = signUserToken(targetUser, '7d');
    setAuthCookie(res, token);

    return res.json({
      success: true,
      message: 'Password reset successful! You are now logged in.',
      token,
      user: {
        id: targetUser._id,
        name: targetUser.name || targetUser.FullName,
        email: targetUser.email,
        isVip: targetUser.isVip,
        role: targetUser.role,
        dailyDownloads: targetUser.dailyDownloads || 0
      }
    });
  } catch (err) {
    console.error('[Verify Reset Error]', err.message);
    return res.status(500).json({ error: 'Password reset failed.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Login (Direct password auth)
// ─────────────────────────────────────────────────────────────
function verifyLegacyPasswordHash(hashedPassword, providedPassword) {
  try {
    const buffer = Buffer.from(String(hashedPassword || ''), 'base64');
    if (buffer.length < 13 || buffer[0] !== 0x01) return false;
    const prf = buffer.readInt32BE(1);
    const iterCount = buffer.readInt32BE(5);
    const saltLength = buffer.readInt32BE(9);
    if (saltLength < 16 || 13 + saltLength >= buffer.length) return false;
    const salt = buffer.slice(13, 13 + saltLength);
    const subkey = buffer.slice(13 + saltLength);
    const hashAlgorithm = prf === 1 ? 'sha256' : (prf === 2 ? 'sha512' : 'sha256');
    const actualSubkey = crypto.pbkdf2Sync(providedPassword, salt, iterCount, subkey.length, hashAlgorithm);
    return crypto.timingSafeEqual(subkey, actualSubkey);
  } catch {
    return false;
  }
}

router.post('/login', authLimiter, validateBody(loginSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/login', req, res, { issueSession: true });
      }
      return res.status(503).json({ error: 'Authentication service temporarily unavailable.' });
    }

    const normalizedEmail = req.body.email.toLowerCase().trim();
    const { password } = req.body;

    const user = await User.findOne({
      $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
    });

    if (!user) {
      return res.status(400).json({ error: 'Invalid email or password.' });
    }
    if (user.isBanned) {
      return res.status(403).json({ error: user.bannedReason || 'Your account has been banned.' });
    }
    if (user.isActive === false || user.IsActive === false) {
      return res.status(403).json({ error: 'Your account has been suspended. Contact support.' });
    }

    let isMatch = false;
    if (user.password) {
      isMatch = await bcrypt.compare(password, user.password).catch(() => false);
    }
    if (!isMatch && (user.PasswordHash || user.passwordHash)) {
      const altHash = user.PasswordHash || user.passwordHash;
      isMatch = await bcrypt.compare(password, altHash).catch(() => false);
      if (!isMatch) {
        isMatch = verifyLegacyPasswordHash(altHash, password);
      }
    }
    if (!isMatch) {
      return res.status(400).json({ error: 'Invalid email or password.' });
    }

    const isAdmin = getUserRole(user) === 'admin';
    const pendingUpdates = {};

    if (!isAdmin && user.isVip && user.vipExpiresAt && new Date(user.vipExpiresAt) < new Date()) {
      user.isVip = false;
      user.IsVip = false;
      user.vipPlan = 'free';
      pendingUpdates.isVip = false;
      pendingUpdates.IsVip = false;
      pendingUpdates.vipPlan = 'free';
    }
    const isVipActive = isAdmin || !!(user.isVip || user.IsVip);

    const today = new Date().toISOString().split('T')[0];
    if (user.lastDownloadDate !== today) {
      user.dailyDownloads = 0;
      user.lastDownloadDate = today;
      pendingUpdates.dailyDownloads = 0;
      pendingUpdates.lastDownloadDate = today;
    }

    if (Object.keys(pendingUpdates).length > 0) {
      await User.updateOne({ _id: user._id }, { $set: pendingUpdates }).catch(() => {});
    }

    const token = signUserToken(user, '7d');
    setAuthCookie(res, token);

    return res.json({
      success: true,
      message: 'Login successful!',
      token,
      user: {
        id: user._id,
        name: user.name || user.FullName,
        email: user.email || user.Email,
        isVip: isVipActive,
        vipPlan: isAdmin ? 'lifetime' : (user.vipPlan || (isVipActive ? 'active' : 'free')),
        vipExpiresAt: isAdmin ? null : user.vipExpiresAt,
        role: isAdmin ? 'Admin' : (user.role || 'User'),
        dailyDownloads: user.dailyDownloads || 0
      }
    });
  } catch (err) {
    const msg = err?.message || String(err);
    console.error('[Auth Login Error]:', msg);
    if (msg.includes('JWT_SECRET')) {
      return res.status(503).json({
        error: 'Server JWT_SECRET on hosting environment is missing or still uses a blocked weak default.'
      });
    }
    return res.status(500).json({ error: 'Login failed.' });
  }
});

// Logout endpoint clearing cookie and revoking active Bearer/cookie JWTs via tokenVersion bump
router.post('/logout', optionalAuth, async (req, res) => {
  if (req.user?.userId && mongoose.connection.readyState === 1) {
    await User.updateOne({ _id: req.user.userId }, { $inc: { tokenVersion: 1 } }).catch(() => {});
  } else if (req.user?.authSource === 'cloud' && req.user?.cloudToken && isDesktopCloudAuthEnabled()) {
    forwardToCloud({
      apiPath: '/api/auth/logout',
      method: 'POST',
      cloudToken: req.user.cloudToken
    }).catch(() => {});
  }
  clearAuthCookie(res);
  return res.json({ success: true, message: 'Logged out successfully.' });
});

// ─────────────────────────────────────────────────────────────
// Telemetry & Delivery Monitoring (Admin-only)
// ─────────────────────────────────────────────────────────────
router.get('/telemetry/email-stats', adminAuth, async (req, res) => {
  try {
    const [totalDelivered, totalFailed, gmailCount, brevoCount, recentLogs] = await Promise.all([
      EmailLog.countDocuments({ status: 'delivered' }),
      EmailLog.countDocuments({ status: 'failed' }),
      EmailLog.countDocuments({ channel: 'gmail_smtp' }),
      EmailLog.countDocuments({ channel: 'brevo_api' }),
      EmailLog.find().sort({ createdAt: -1 }).limit(10).lean()
    ]);

    return res.json({
      success: true,
      stats: {
        totalDelivered,
        totalFailed,
        gmailSmtpDeliveries: gmailCount,
        brevoApiFailovers: brevoCount
      },
      recentLogs
    });
  } catch {
    return res.status(500).json({ error: 'Failed to retrieve email telemetry' });
  }
});

// ─────────────────────────────────────────────────────────────
// Get Current User Profile
// ─────────────────────────────────────────────────────────────
router.get('/me', authenticateToken, async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/me', req, res, {
          method: 'GET',
          useCloudBearer: true,
          offlineFallback: () => res.json({
            id: req.user.userId,
            name: req.userDoc?.name || 'SaveZonix User',
            email: req.user.email,
            isVip: Boolean(req.user.isVip),
            vipPlan: req.userDoc?.vipPlan || (req.user.isVip ? 'active' : 'free'),
            vipExpiresAt: req.userDoc?.vipExpiresAt || null,
            role: req.user.role === 'admin' ? 'Admin' : (req.userDoc?.role || 'User'),
            dailyDownloads: req.userDoc?.dailyDownloads || 0,
            isActive: true,
            offlineSynced: false
          })
        });
      }
      return res.status(503).json({ error: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId).select('-password -PasswordHash -passwordHash');
    if (!user) return res.status(404).json({ error: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ error: 'Account is suspended or banned.' });

    const isAdmin = getUserRole(user) === 'admin';

    if (!isAdmin && user.isVip && user.vipExpiresAt && new Date(user.vipExpiresAt) < new Date()) {
      user.isVip = false;
      user.IsVip = false;
      user.vipPlan = 'free';
      await user.save();
    }
    const isVipActive = isAdmin || !!(user.isVip || user.IsVip);

    return res.json({
      id: user._id,
      name: user.name || user.FullName,
      email: user.email,
      isVip: isVipActive,
      vipPlan: isAdmin ? 'lifetime' : (user.vipPlan || (isVipActive ? 'active' : 'free')),
      vipExpiresAt: isAdmin ? null : user.vipExpiresAt,
      role: isAdmin ? 'Admin' : (user.role || 'User'),
      dailyDownloads: user.dailyDownloads || 0,
      isActive: user.isActive !== false
    });
  } catch {
    return res.status(500).json({ error: 'Failed to fetch user session' });
  }
});

// ─────────────────────────────────────────────────────────────
// Full User Profile & Quota Stats for User Dashboard
// ─────────────────────────────────────────────────────────────
router.get('/profile', authenticateToken, async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/profile', req, res, {
          method: 'GET',
          useCloudBearer: true,
          offlineFallback: () => res.json({
            success: true,
            offlineSynced: false,
            user: {
              id: req.user.userId,
              name: req.userDoc?.name || 'SaveZonix User',
              email: req.user.email,
              role: req.user.role,
              isVip: Boolean(req.user.isVip),
              vipExpiresAt: req.userDoc?.vipExpiresAt || null,
              plan: {
                name: req.user.isVip ? 'VIP Active' : 'Desktop Offline',
                slug: req.userDoc?.vipPlan || 'desktop',
                dailyDownloadLimit: -1,
                maxVideoQuality: '4K',
                maxAudioQuality: '320kbps',
                playlistDownload: true,
                speedPriority: Boolean(req.user.isVip),
                ads: false
              },
              quota: {
                dailyLimit: -1,
                usedToday: req.userDoc?.dailyDownloads || 0,
                remainingToday: 999999,
                resetsAt: getNextMidnightIST()
              }
            }
          })
        });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId).select('-password -PasswordHash -passwordHash');
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    await checkUserSubscription(user);

    const isAdmin = getUserRole(user) === 'admin';

    let plan = null;
    if (user.planId) {
      plan = await publicCache.getOrLoad(
        `plan:id:${String(user.planId)}`,
        () => Plan.findById(user.planId).lean(),
        { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
      );
    }
    if (!plan) {
      const slug = String(user.planSlug || 'free').toLowerCase();
      plan = await publicCache.getOrLoad(
        `plan:slug:${slug}`,
        () => Plan.findOne({ slug }).lean(),
        { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000, skipCacheIf: (v) => !v }
      );
    }
    if (!plan) {
      plan = {
        name: 'Free',
        slug: 'free',
        dailyDownloadLimit: 3,
        maxVideoQuality: '720p',
        maxAudioQuality: 128,
        playlistDownload: false
      };
    }

    const midnightIST = getMidnightIST();
    const usedToday = await UsageLog.countDocuments({
      userId: user._id,
      status: 'completed',
      timestamp: { $gte: midnightIST }
    });

    const dailyLimit = isAdmin
      ? -1
      : (user.customDailyLimit !== null && user.customDailyLimit !== undefined
          ? user.customDailyLimit
          : plan.dailyDownloadLimit);

    const maxVideoQuality = isAdmin
      ? '4K'
      : (user.customMaxQuality || plan.maxVideoQuality);

    return res.json({
      success: true,
      user: {
        id: user._id,
        name: user.name,
        email: user.email,
        role: user.role,
        isVip: user.isVip,
        vipExpiresAt: user.vipExpiresAt,
        plan: {
          id: plan._id,
          name: plan.name,
          slug: plan.slug,
          billingPeriod: plan.billingPeriod,
          dailyDownloadLimit: dailyLimit,
          maxVideoQuality,
          maxAudioQuality: plan.maxAudioQuality,
          playlistDownload: plan.playlistDownload,
          speedPriority: plan.speedPriority,
          ads: plan.ads
        },
        quota: {
          dailyLimit,
          usedToday,
          remainingToday: dailyLimit === -1 ? 999999 : Math.max(0, dailyLimit - usedToday),
          resetsAt: getNextMidnightIST()
        }
      }
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to retrieve profile' });
  }
});

// ─────────────────────────────────────────────────────────────
// Change Password Endpoint (requires current password + rotates tokenVersion)
// ─────────────────────────────────────────────────────────────
router.post('/change-password', authenticateToken, validateBody(changePasswordSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/change-password', req, res, { issueSession: true, useCloudBearer: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const { currentPassword, newPassword } = req.body;

    const user = await User.findById(req.user.userId);
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    const existingHash = user.password || user.PasswordHash;
    if (!existingHash) {
      return res.status(400).json({
        success: false,
        message: 'Password sign-in is not configured for this account. Use Forgot Password to set a password.'
      });
    }

    const isMatch = await bcrypt.compare(currentPassword, existingHash);
    if (!isMatch) {
      return res.status(400).json({ success: false, message: 'Current password is incorrect.' });
    }

    user.password = await bcrypt.hash(newPassword, 10);
    user.PasswordHash = undefined;
    user.passwordHash = undefined;
    user.passwordChangedAt = new Date();
    user.tokenVersion = (user.tokenVersion ?? 0) + 1;
    await user.save();

    const newToken = signUserToken(user, '7d');
    setAuthCookie(res, newToken);

    sendSecurityAlertEmail(user.email, 'Password Changed', getClientMeta(req)).catch(() => {});

    return res.json({
      success: true,
      message: 'Password changed successfully.',
      token: newToken
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to change password.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Google OAuth Sign-In Endpoint (Cryptographically Verified ID Token)
// ─────────────────────────────────────────────────────────────
router.post('/google', authLimiter, validateBody(googleAuthSchema), async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled()) {
        return proxyCloudAuthEndpoint('/api/auth/google', req, res, { issueSession: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const googleClientId = (process.env.GOOGLE_CLIENT_ID || '').trim();
    if (!googleClientId) {
      return res.status(503).json({
        success: false,
        message: 'Google Sign-In is not configured on this server.'
      });
    }

    const rawIdToken = (req.body.idToken || req.body.credential || '').trim();
    let tokenInfo = null;
    try {
      tokenInfo = await verifyGoogleIdToken(rawIdToken, googleClientId);
    } catch (verifyErr) {
      return res.status(401).json({ success: false, message: verifyErr.message || 'Invalid or expired Google authentication token.' });
    }

    const normalizedEmail = String(tokenInfo.email).toLowerCase().trim();
    let user = await User.findOne({
      $or: [{ email: normalizedEmail }, { Email: normalizedEmail }]
    });

    if (user && !isUserActive(user)) {
      return res.status(403).json({ success: false, message: 'Your account is suspended or banned.' });
    }

    const freePlan = await getFreePlanCached();
    if (!user) {
      if (isPrivateMode() && !isEmailAllowedInPrivateMode(normalizedEmail)) {
        return res.status(403).json({
          success: false,
          message: 'This is a private project.',
          error: 'This is a private project.'
        });
      }
      if (req.body.ageAndTermsAccepted !== true) {
        return res.status(400).json({
          success: false,
          message: 'You must confirm you are 18+ and accept the Terms & Privacy Policy before registering.'
        });
      }
      user = await User.create({
        name: String(tokenInfo.name || normalizedEmail.split('@')[0]).slice(0, 60),
        email: normalizedEmail,
        role: 'free',
        planId: freePlan ? freePlan._id : null,
        planSlug: 'free',
        isActive: true,
        emailConfirmed: true,
        tokenVersion: 0,
        consentAccepted: true,
        isAdultDeclared: true,
        consentAcceptedAt: new Date(),
        consentPolicyVersion: CURRENT_POLICY_VERSION,
        marketingOptIn: Boolean(req.body.marketingOptIn),
        marketingOptInAt: req.body.marketingOptIn ? new Date() : null
      });
      adminCache.invalidate('admin:stats');
    }

    const token = signUserToken(user, '7d');
    setAuthCookie(res, token);

    return res.json({
      success: true,
      token,
      user: {
        id: user._id,
        name: user.name,
        email: user.email,
        role: user.role,
        isVip: user.isVip,
        planSlug: user.planSlug || 'free'
      }
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Google Sign-In verification failed.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Profile Edit (Right to Correction — DPDP)
// ─────────────────────────────────────────────────────────────
async function handleUpdateProfile(req, res) {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/profile', req, res, { method: 'PUT', useCloudBearer: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId);
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    const cleanName = req.body.name.trim();
    user.name = cleanName;
    user.FullName = cleanName;
    await user.save();

    return res.json({
      success: true,
      message: 'Profile updated successfully.',
      user: {
        id: user._id,
        name: user.name,
        email: user.email,
        role: user.role,
        isVip: user.isVip
      }
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to update profile.' });
  }
}

router.put('/profile', authenticateToken, validateBody(updateProfileSchema), handleUpdateProfile);
router.patch('/profile', authenticateToken, validateBody(updateProfileSchema), handleUpdateProfile);

// ─────────────────────────────────────────────────────────────
// Export Own Data (Right to Access — DPDP JSON Export)
// ─────────────────────────────────────────────────────────────
router.get('/my-data', authenticateToken, async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/my-data', req, res, { method: 'GET', useCloudBearer: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId).select('-password -PasswordHash -passwordHash').lean();
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    const normalizedEmail = String(user.email || user.Email || '').toLowerCase().trim();
    const [downloadHistory, usageLogs, payments, feedback] = await Promise.all([
      DownloadHistory.find({ userId: user._id }).sort({ createdAt: -1 }).limit(500).select('-ipAddress').lean(),
      UsageLog.find({ userId: user._id }).sort({ timestamp: -1 }).limit(500).select('-ipAddress').lean(),
      Payment.find({ $or: [{ userId: user._id }, { userEmail: normalizedEmail }] })
        .sort({ createdAt: -1 })
        .select('orderId paymentId amount currency plan billingPeriod couponCode mode status createdAt updatedAt')
        .lean(),
      normalizedEmail
        ? Feedback.find({ email: normalizedEmail }).sort({ createdAt: -1 }).select('source rating reasons comment email createdAt').lean()
        : Promise.resolve([])
    ]);

    return res.json({
      success: true,
      exportedAt: new Date().toISOString(),
      data: {
        account: {
          id: user._id,
          name: user.name || user.FullName,
          email: normalizedEmail,
          role: user.role,
          planSlug: user.planSlug,
          isVip: user.isVip,
          vipExpiresAt: user.vipExpiresAt,
          consentAccepted: Boolean(user.consentAccepted),
          consentAcceptedAt: user.consentAcceptedAt || null,
          consentPolicyVersion: user.consentPolicyVersion || null,
          isAdultDeclared: Boolean(user.isAdultDeclared),
          marketingOptIn: Boolean(user.marketingOptIn),
          createdAt: user.createdAt
        },
        downloadHistory,
        usageLogs,
        payments,
        feedback
      }
    });
  } catch {
    return res.status(500).json({ success: false, message: 'Failed to export account data.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Send Account Deletion Confirmation OTP (for passwordless / OTP flow)
// ─────────────────────────────────────────────────────────────
router.post('/send-delete-otp', authenticateToken, otpRateLimiter, async (req, res) => {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/send-delete-otp', req, res, { useCloudBearer: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId);
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    const normalizedEmail = String(user.email || user.Email || '').toLowerCase().trim();
    const existingOtp = await OtpToken.findOne({ email: normalizedEmail, type: 'delete' });
    if (existingOtp && existingOtp.lastSentAt) {
      const elapsedMs = Date.now() - new Date(existingOtp.lastSentAt).getTime();
      if (elapsedMs < 60000) {
        const remainingSec = Math.ceil((60000 - elapsedMs) / 1000);
        return res.status(429).json({
          success: false,
          message: `Please wait ${remainingSec} seconds before requesting another confirmation code.`
        });
      }
    }

    const otp = generateOtp();
    await OtpToken.findOneAndUpdate(
      { email: normalizedEmail, type: 'delete' },
      {
        email: normalizedEmail,
        otpHash: hashWithPepper(otp),
        magicTokenHash: null,
        resetGrantHash: null,
        used: false,
        type: 'delete',
        attempts: 0,
        lastSentAt: new Date(),
        createdAt: new Date()
      },
      { upsert: true, new: true }
    );

    await sendOtpEmail(normalizedEmail, otp, 'reset');
    return res.json({
      success: true,
      message: `Account deletion confirmation OTP sent to ${normalizedEmail}.`
    });
  } catch {
    return res.status(503).json({ success: false, message: 'Failed to send deletion confirmation code.' });
  }
});

// ─────────────────────────────────────────────────────────────
// Self-Serve Account Deletion (Right to Erasure — DPDP)
// ─────────────────────────────────────────────────────────────
async function handleDeleteAccount(req, res) {
  try {
    if (mongoose.connection.readyState !== 1) {
      if (isDesktopCloudAuthEnabled() && req.user?.authSource === 'cloud') {
        return proxyCloudAuthEndpoint('/api/auth/delete-account', req, res, { useCloudBearer: true });
      }
      return res.status(503).json({ success: false, message: 'Authentication service temporarily unavailable.' });
    }
    const user = await User.findById(req.user.userId);
    if (!user) return res.status(404).json({ success: false, message: 'User not found.' });
    if (!isUserActive(user)) return res.status(403).json({ success: false, message: 'Account is suspended or banned.' });

    if (getUserRole(user) === 'admin') {
      return res.status(403).json({
        success: false,
        message: 'Admin accounts cannot be self-deleted via user portal. Rotate or demote via database administrator.'
      });
    }

    const normalizedEmail = String(user.email || user.Email || '').toLowerCase().trim();
    const { password, otp } = req.body || {};

    let verified = false;
    if (password && (user.password || user.PasswordHash)) {
      verified = await bcrypt.compare(password, user.password || user.PasswordHash);
    }

    if (!verified && otp) {
      const record = await OtpToken.findOne({ email: normalizedEmail, type: 'delete', used: { $ne: true } });
      if (record) {
        if (record.attempts >= 5) {
          await OtpToken.deleteOne({ _id: record._id });
          return res.status(400).json({ success: false, message: 'Too many invalid OTP attempts. Request a new code.' });
        }
        if (timingSafeEqualStr(hashWithPepper(String(otp).trim()), record.otpHash)) {
          await OtpToken.deleteOne({ _id: record._id });
          verified = true;
        } else {
          record.attempts = (record.attempts || 0) + 1;
          await record.save();
        }
      }
    }

    if (!verified) {
      return res.status(400).json({
        success: false,
        message: 'Invalid password or verification OTP. Account deletion rejected.'
      });
    }

    await Promise.all([
      DownloadHistory.deleteMany({ $or: [{ userId: user._id }, { userId: String(user._id) }] }),
      UsageLog.deleteMany({ $or: [{ userId: user._id }, { userId: String(user._id) }] }),
      OtpToken.deleteMany({ email: normalizedEmail }),
      Feedback.updateMany(
        { email: normalizedEmail },
        { $set: { email: '' }, $unset: { ip: '', userAgent: '' } }
      ),
      Payment.updateMany(
        { $or: [{ userId: user._id }, { userEmail: normalizedEmail }] },
        { $set: { userName: 'Deleted User', userEmail: 'deleted@anonymized.local' } }
      )
    ]);

    await User.deleteOne({ _id: user._id });
    clearAuthCookie(res);
    adminCache.invalidate('admin:stats');
    adminCache.invalidate('admin:diagnostics');

    return res.json({
      success: true,
      message: 'Your account and associated personal data have been deleted/anonymized.'
    });
  } catch (err) {
    console.error('[Delete Account Error]', err.message);
    return res.status(500).json({ success: false, message: 'Failed to delete account.' });
  }
}

router.post('/delete-account', authenticateToken, validateBody(deleteAccountSchema), handleDeleteAccount);
router.delete('/account', authenticateToken, validateBody(deleteAccountSchema), handleDeleteAccount);

router.verifyGoogleIdToken = verifyGoogleIdToken;
module.exports = router;
