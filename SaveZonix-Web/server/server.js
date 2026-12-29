const path = require('path');
const http = require('http');
const fs = require('fs');
const dns = require('node:dns');
if (process.env.SAVEZONIX_ENV_PATH && fs.existsSync(process.env.SAVEZONIX_ENV_PATH)) {
  require('dotenv').config({ path: process.env.SAVEZONIX_ENV_PATH });
}
require('dotenv').config({ path: path.resolve(__dirname, '.env') });
require('dotenv').config({ path: path.resolve(__dirname, '../.env') });
const express = require('express');
const mongoose = require('mongoose');
const cors = require('cors');
const { Server } = require('socket.io');

const authRoutes = require('./routes/auth');
const configRoutes = require('./routes/config');
const adminRoutes = require('./routes/admin');
const extensionUpdatesRoutes = require('./routes/extension-updates');
const paymentRoutes = require('./routes/payment');
const playlistRoutes = require('./routes/playlist');
const downloadsRoutes = require('./routes/downloads');
const feedbackRoutes = require('./routes/feedback');
const contactRoutes = require('./routes/contact');
const plansRoutes = require('./routes/plans');
const downloadManager = require('./services/DownloadManager');
const { securityHeaders } = require('./middleware/securityHeaders');
const { publicApiLimiter, downloadApiLimiter } = require('./middleware/rateLimiter');
const {
  AUTH_COOKIE_NAME,
  parseCookie,
  resolveVerifiedUserFromToken,
  optionalAuth,
  requireAuthInPrivateMode
} = require('./middleware/auth');
const { verifyTaskRoomToken } = require('./utils/signedUrls');
const { sanitizeMongoInput, sanitizeHeaderFilename } = require('./utils/sanitize');
const { validateBody, telemetryRecordSchema } = require('./middleware/validate');
const { isProduction, isPrivateMode, assertPaymentModeSafe } = require('./config/env');

// Crash prevention guards for unhandled background stream rejections
process.on('unhandledRejection', (reason) => {
  console.error('[Unhandled Rejection at Promise]:', reason);
});
process.on('uncaughtException', (err) => {
  console.error('[Uncaught Exception]:', err);
});

const allowedCorsOrigins = new Set([
  'https://savezonix-pro.vercel.app',
  'https://www.savezonix-pro.vercel.app',
  ...(process.env.CORS_ORIGINS ? process.env.CORS_ORIGINS.split(',').map((s) => s.trim().replace(/\/+$/, '')) : []),
  ...(process.env.FRONTEND_URL ? process.env.FRONTEND_URL.split(',').map((s) => s.trim().replace(/\/+$/, '')) : []),
  ...(process.env.CLIENT_URL ? process.env.CLIENT_URL.split(',').map((s) => s.trim().replace(/\/+$/, '')) : [])
]);

if (!isProduction() || process.env.DESKTOP_LOCAL === 'true') {
  allowedCorsOrigins.add('http://localhost:5173');
  allowedCorsOrigins.add('http://127.0.0.1:5173');
  allowedCorsOrigins.add('http://localhost:3000');
  allowedCorsOrigins.add('http://127.0.0.1:3000');
  allowedCorsOrigins.add('http://localhost:5001');
  allowedCorsOrigins.add('http://127.0.0.1:5001');
}

const allowedExtensionOrigins = new Set(
  (process.env.ALLOWED_EXTENSION_IDS ? process.env.ALLOWED_EXTENSION_IDS.split(',') : [])
    .map((id) => id.trim().toLowerCase().replace(/^chrome-extension:\/\//, '').replace(/\/+$/, ''))
    .filter((id) => /^[a-p]{32}$/.test(id))
    .map((id) => `chrome-extension://${id}`)
);

const EXTENSION_SAFE_PATH_PREFIXES = [
  '/api/health',
  '/api/system/health',
  '/api/playlist',
  '/api/downloads',
  '/api/plans',
  '/api/app-config'
];

function isValidChromeExtensionOrigin(cleanOrigin) {
  return /^chrome-extension:\/\/[a-p]{32}$/.test(cleanOrigin);
}

function isAllowedExtensionOrigin(cleanOrigin, reqPath = '') {
  if (!isValidChromeExtensionOrigin(cleanOrigin)) {
    return false;
  }
  if (allowedExtensionOrigins.size > 0) {
    return allowedExtensionOrigins.has(cleanOrigin);
  }
  // When no explicit extension ID is pinned (unpacked local/self-hosted builds), restrict extension CORS
  // strictly away from credentialed auth/admin/payment endpoints.
  const normalizedPath = String(reqPath || '').split('?')[0];
  return EXTENSION_SAFE_PATH_PREFIXES.some(
    (prefix) => normalizedPath === prefix || normalizedPath.startsWith(`${prefix}/`)
  );
}

function socketCorsOriginValidator(origin, callback) {
  if (!origin) return callback(null, true);
  const cleanOrigin = origin.trim().replace(/\/+$/, '');
  if (allowedCorsOrigins.has(cleanOrigin) || allowedExtensionOrigins.has(cleanOrigin)) {
    return callback(null, true);
  }
  return callback(new Error('Origin not permitted by CORS policy'));
}

function createHttpCorsOptionsDelegate() {
  return (req, callback) => {
    const origin = req.headers.origin;
    const baseOptions = {
      methods: ['GET', 'POST', 'PUT', 'DELETE', 'OPTIONS'],
      allowedHeaders: ['Content-Type', 'Authorization', 'x-admin-key', 'x-guest-fingerprint'],
      credentials: true
    };
    if (!origin) {
      return callback(null, { ...baseOptions, origin: true });
    }
    const cleanOrigin = origin.trim().replace(/\/+$/, '');
    if (allowedCorsOrigins.has(cleanOrigin) || isAllowedExtensionOrigin(cleanOrigin, req.originalUrl || req.path)) {
      return callback(null, { ...baseOptions, origin: true });
    }
    return callback(new Error('Origin not permitted by CORS policy'));
  };
}

const app = express();
const isCloudReverseProxy = Boolean(
  process.env.RENDER ||
  process.env.RENDER_SERVICE_ID ||
  process.env.HEROKU ||
  process.env.DYNO ||
  process.env.RAILWAY_ENVIRONMENT ||
  process.env.TRUST_PROXY === 'true' ||
  process.env.TRUST_PROXY === '1'
);
app.set('trust proxy', isCloudReverseProxy ? 1 : false);
app.disable('x-powered-by');

const server = http.createServer(app);
const io = new Server(server, {
  cors: {
    origin: socketCorsOriginValidator,
    methods: ['GET', 'POST', 'PUT', 'DELETE', 'OPTIONS'],
    credentials: true
  }
});

const PORT = process.env.PORT || 5001;
const HOST = process.env.HOST || '0.0.0.0';
const MONGO_URI = process.env.MONGO_URI || 'mongodb://localhost:27017/saveZonix';
if (MONGO_URI.startsWith('mongodb+srv://')) {
  dns.setServers(['8.8.8.8', '1.1.1.1']);
}

downloadManager.setSocketIO(io);

// Authenticate Socket.IO handshakes and scope rooms by verified user / signed task tokens
io.use(async (socket, next) => {
  try {
    const authHeaderToken = typeof socket.handshake.auth?.token === 'string'
      ? socket.handshake.auth.token.trim()
      : '';
    const cookieToken = parseCookie({ headers: socket.handshake.headers }, AUTH_COOKIE_NAME) || '';
    const token = authHeaderToken || cookieToken;

    if (token) {
      const verified = await resolveVerifiedUserFromToken(token).catch(() => null);
      if (verified && verified.decoded) {
        socket.data.user = verified.decoded;
        return next();
      }
      if (isPrivateMode()) {
        return next(new Error('Invalid authentication token'));
      }
    } else if (isPrivateMode()) {
      return next(new Error('Authentication required in private mode'));
    }

    socket.data.user = null;
    return next();
  } catch {
    return next(new Error('Socket authentication error'));
  }
});

io.on('connection', (socket) => {
  if (socket.data?.user?.userId) {
    socket.join(`user:${socket.data.user.userId}`);
  }

  socket.on('subscribe:task', ({ taskId, taskToken } = {}) => {
    if (typeof taskId !== 'string' || typeof taskToken !== 'string') return;
    const check = verifyTaskRoomToken(taskId.trim(), taskToken.trim());
    if (!check.valid) return;
    if (check.ownerId && (!socket.data?.user || String(socket.data.user.userId) !== check.ownerId)) {
      return;
    }
    socket.join(`task:${taskId.trim()}`);
  });

  socket.on('disconnect', () => {});
});

const MUTATING_METHODS = new Set(['POST', 'PUT', 'PATCH', 'DELETE']);

function isSameHostOrigin(originStr, hostHeader) {
  if (!originStr || !hostHeader) return false;
  try {
    const u = new URL(originStr);
    return u.host.toLowerCase() === String(hostHeader).trim().toLowerCase();
  } catch {
    return false;
  }
}

/**
 * Mitigates cross-site request forgery on SameSite=None cookie-authenticated mutating requests.
 * Requests carrying explicit Bearer / x-admin-key credentials, no auth cookie, or Razorpay HMAC webhooks bypass cleanly.
 */
function csrfOriginProtection(req, res, next) {
  if (!MUTATING_METHODS.has(req.method)) return next();

  const fullPath = String(req.originalUrl || req.path || '').split('?')[0];
  if (fullPath === '/api/payment/webhook') return next();

  const authHeader = typeof req.headers['authorization'] === 'string' ? req.headers['authorization'].trim() : '';
  const adminKeyHeader = typeof req.headers['x-admin-key'] === 'string' ? req.headers['x-admin-key'].trim() : '';
  if (authHeader.toLowerCase().startsWith('bearer ') || adminKeyHeader) {
    return next();
  }

  const cookieToken = parseCookie(req, AUTH_COOKIE_NAME);
  if (!cookieToken) {
    return next();
  }

  const originHeader = typeof req.headers['origin'] === 'string'
    ? req.headers['origin'].trim().replace(/\/+$/, '')
    : '';
  const refererHeader = typeof req.headers['referer'] === 'string' ? req.headers['referer'].trim() : '';
  const fetchSite = typeof req.headers['sec-fetch-site'] === 'string'
    ? req.headers['sec-fetch-site'].trim().toLowerCase()
    : '';
  const hostHeader = req.headers['host'] || '';

  const isTrustedOrigin = (candidate) => Boolean(
    candidate && (
      allowedCorsOrigins.has(candidate) ||
      isSameHostOrigin(candidate, hostHeader) ||
      isAllowedExtensionOrigin(candidate, fullPath)
    )
  );

  if (originHeader) {
    if (!isTrustedOrigin(originHeader)) {
      return res.status(403).json({
        success: false,
        code: 'CSRF_ORIGIN_DENIED',
        message: 'Cross-site request rejected: untrusted Origin.'
      });
    }
    return next();
  }

  if (refererHeader) {
    try {
      const refOrigin = new URL(refererHeader).origin.replace(/\/+$/, '');
      if (!isTrustedOrigin(refOrigin)) {
        return res.status(403).json({
          success: false,
          code: 'CSRF_ORIGIN_DENIED',
          message: 'Cross-site request rejected: untrusted Referer.'
        });
      }
      return next();
    } catch {
      return res.status(403).json({
        success: false,
        code: 'CSRF_ORIGIN_DENIED',
        message: 'Cross-site request rejected: malformed Referer.'
      });
    }
  }

  if (fetchSite === 'cross-site') {
    return res.status(403).json({
      success: false,
      code: 'CSRF_ORIGIN_DENIED',
      message: 'Cross-site cookie mutation rejected.'
    });
  }

  return next();
}

// Core Security & Parsing Middleware
app.use(securityHeaders);
app.use(cors(createHttpCorsOptionsDelegate()));
app.use('/api', csrfOriginProtection);
app.use(express.json({
  limit: '1mb',
  verify: (req, res, buf) => {
    req.rawBody = buf;
  }
}));
app.use(sanitizeMongoInput);
app.use('/api', publicApiLimiter);

// Strict installer-only public route (user media files live under downloads/media and require /api/downloads/media HMAC auth)
const downloadsDir = path.resolve(__dirname, '../downloads');
app.get('/api/downloads/file/:filename', (req, res) => {
  const safeName = path.basename(String(req.params.filename || ''));
  if (!/^SaveZonix-Setup(?:[-.\w]*)\.exe$/i.test(safeName)) {
    return res.status(404).json({ success: false, message: 'Installer artifact not found' });
  }
  const candidate = path.resolve(downloadsDir, safeName);
  const prefix = downloadsDir.endsWith(path.sep) ? downloadsDir : downloadsDir + path.sep;
  if (!candidate.startsWith(prefix) || !fs.existsSync(candidate)) {
    return res.status(404).json({ success: false, message: 'Installer artifact not found' });
  }
  res.setHeader('X-Content-Type-Options', 'nosniff');
  res.setHeader('Content-Disposition', `attachment; filename="${sanitizeHeaderFilename(safeName, 'SaveZonix-Setup.exe')}"`);
  return res.sendFile(candidate);
});

// API Routes
app.use('/api/auth', authRoutes);
app.use('/api/app-config', configRoutes);
app.use('/api/admin', adminRoutes);
app.use('/api/payment', paymentRoutes);
app.post('/api/telemetry/record-download', downloadApiLimiter, requireAuthInPrivateMode, optionalAuth, validateBody(telemetryRecordSchema), adminRoutes.recordDownloadHandler);
app.use('/api/playlist', playlistRoutes);
app.use('/api/downloads', downloadsRoutes);
app.use('/api/plans', plansRoutes);
app.use('/api/feedback', feedbackRoutes);
app.use('/api/contact', contactRoutes);
app.use('/api/extension-updates.xml', extensionUpdatesRoutes);

// Minimal Public Health Check (internal diagnostics remain restricted to adminAuth endpoints)
const healthHandler = (req, res) => {
  res.json({
    app: 'SaveZonix',
    status: 'ok',
    version: '2.5.4',
    timestamp: new Date()
  });
};
app.get('/api/health', healthHandler);
app.get('/api/system/health', healthHandler);

// API 404 Handler
app.use('/api', (req, res) => {
  res.status(404).json({ success: false, message: `API endpoint not found: ${req.method} ${req.originalUrl}` });
});

// Global API Error Handler (sanitized in production)
app.use((err, req, res, next) => {
  if (err.message === 'Origin not permitted by CORS policy') {
    return res.status(403).json({ success: false, message: 'CORS origin denied' });
  }
  console.error('[API Server Error]', err);
  if (err.type === 'entity.parse.failed') {
    return res.status(400).json({ success: false, message: 'Malformed JSON payload' });
  }
  if (req.path.startsWith('/api')) {
    const status = err.status || 500;
    const message = (isProduction() && status >= 500)
      ? 'Internal server error occurred.'
      : (err.message || 'Internal server error occurred.');
    return res.status(status).json({
      success: false,
      message
    });
  }
  next(err);
});

// Dynamic robots.txt honoring PRIVATE_MODE
app.get('/robots.txt', (req, res) => {
  res.setHeader('Content-Type', 'text/plain; charset=utf-8');
  if (isPrivateMode()) {
    return res.send('User-agent: *\nDisallow: /\n');
  }
  return res.send('User-agent: *\nAllow: /\nDisallow: /admin\nDisallow: /admin/\nDisallow: /api/\n');
});

// Serve React SPA Frontend
const clientDist = path.resolve(__dirname, '../client/dist');
if (fs.existsSync(clientDist)) {
  app.use(express.static(clientDist));
  app.get('*', (req, res, next) => {
    if (req.path.startsWith('/api') || req.path.startsWith('/socket.io')) {
      return next();
    }
    res.sendFile(path.join(clientDist, 'index.html'));
  });
} else {
  app.get('/', (req, res) => {
    res.send('SaveZonix MERN Core API & Download Engine is Live.');
  });
}

let warmupFallbackTimer = null;

if (require.main === module) {
  try {
    assertPaymentModeSafe(process.env.RAZORPAY_KEY_ID || '');
  } catch (paymentBootErr) {
    console.error(paymentBootErr.message);
    process.exit(1);
  }

  server.listen(PORT, HOST, () => {
    console.log(`[SaveZonix Server] MERN Server running on http://${HOST === '0.0.0.0' ? 'localhost' : HOST}:${PORT}`);
    warmupFallbackTimer = setTimeout(() => {
      require('./services/MediaResolver').warmup().catch(() => {});
    }, 2500);
  });

  mongoose.connect(MONGO_URI, { serverSelectionTimeoutMS: 5000 })
    .then(async () => {
      if (warmupFallbackTimer) {
        clearTimeout(warmupFallbackTimer);
        warmupFallbackTimer = null;
      }
      console.log('[SaveZonix Server] Connected to MongoDB.');
      try {
        const Plan = require('./models/Plan');
        const AppConfig = require('./models/AppConfig');
        const count = await Plan.countDocuments();
        if (count === 0) {
          console.log('[SaveZonix Server] Initializing default subscription plans...');
          const { seedDefaultPlansOnly } = require('./seeds/seedDefaultPlans');
          await seedDefaultPlansOnly({ disconnect: false });
        } else {
          await Plan.updateOne({ slug: 'free', dailyDownloadLimit: { $in: [2, 5, 10] } }, { $set: { dailyDownloadLimit: 3 } });
        }

        const config = await AppConfig.findOne();
        if (config) {
          if (config.razorpayKeyId) {
            try {
              assertPaymentModeSafe(config.razorpayKeyId);
            } catch (dbPaymentErr) {
              console.error(dbPaymentErr.message);
              process.exit(1);
            }
          }
          let dirty = false;
          if (config.guestDailyLimit === 2 || config.guestDailyLimit === 10 || !config.guestDailyLimit) {
            config.guestDailyLimit = 3;
            dirty = true;
          }
          if (config.freeDailyLimit === 5 || config.freeDailyLimit === 10 || !config.freeDailyLimit) {
            config.freeDailyLimit = 3;
            dirty = true;
          }
          if (dirty) {
            await config.save();
            console.log('[SaveZonix Server] Synced AppConfig daily limits (Free: 3, Guest: 3)');
          }
          if (config.youtubeCookie) {
            try {
              const mediaResolver = require('./services/MediaResolver');
              mediaResolver.setCookie(config.youtubeCookie, { source: 'admin_db' });
              console.log('[SaveZonix Server] Loaded YouTube extractor cookie from Admin DB config');
            } catch (cookieErr) {
              console.warn('[SaveZonix Server] DB YouTube cookie ignored:', cookieErr.message);
            }
          }
        }
      } catch (seedErr) {
        console.warn('[SaveZonix Server] Auto-seed notice:', seedErr.message);
      }
      require('./services/MediaResolver').warmup().catch(() => {});
    })
    .catch((err) => {
      if (warmupFallbackTimer) {
        clearTimeout(warmupFallbackTimer);
        warmupFallbackTimer = null;
      }
      console.warn(`[SaveZonix Server] MongoDB connection notice: ${err.message} (Running in fallback mode)`);
      require('./services/MediaResolver').warmup().catch(() => {});
    });

  // Graceful shutdown for Render/Docker zero-downtime restarts
  const gracefulShutdown = (signal) => {
    console.log(`[SaveZonix Server] Received ${signal}, shutting down gracefully...`);
    if (warmupFallbackTimer) {
      clearTimeout(warmupFallbackTimer);
      warmupFallbackTimer = null;
    }
    downloadManager.stopCleanupTimer?.();
    io.close(() => {});
    server.close(() => {
      mongoose.connection.close(false).then(() => process.exit(0)).catch(() => process.exit(0));
    });
    setTimeout(() => process.exit(0), 5000).unref();
  };
  process.on('SIGTERM', () => gracefulShutdown('SIGTERM'));
  process.on('SIGINT', () => gracefulShutdown('SIGINT'));
}

module.exports = { app, server, io };
