const path = require('path');
const http = require('http');
const fs = require('fs');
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
const { optionalAuth, requireAuthInPrivateMode } = require('./middleware/auth');
const { sanitizeMongoInput, sanitizeHeaderFilename } = require('./utils/sanitize');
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

if (!isProduction()) {
  allowedCorsOrigins.add('http://localhost:5173');
  allowedCorsOrigins.add('http://127.0.0.1:5173');
  allowedCorsOrigins.add('http://localhost:3000');
  allowedCorsOrigins.add('http://127.0.0.1:3000');
  allowedCorsOrigins.add('http://localhost:5001');
  allowedCorsOrigins.add('http://127.0.0.1:5001');
}

function corsOriginValidator(origin, callback) {
  // Allow same-origin, server-to-server, mobile download managers, and Chrome/Firefox extensions
  if (!origin) return callback(null, true);
  const cleanOrigin = origin.trim().replace(/\/+$/, '');
  if (
    allowedCorsOrigins.has(cleanOrigin) ||
    cleanOrigin.startsWith('chrome-extension://') ||
    cleanOrigin.startsWith('moz-extension://')
  ) {
    return callback(null, true);
  }
  return callback(new Error('Origin not permitted by CORS policy'));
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
    origin: corsOriginValidator,
    methods: ['GET', 'POST', 'PUT', 'DELETE', 'OPTIONS'],
    credentials: true
  }
});

const PORT = process.env.PORT || 5001;
const MONGO_URI = process.env.MONGO_URI || 'mongodb://localhost:27017/SaveZonixDb';

downloadManager.setSocketIO(io);

io.on('connection', (socket) => {
  console.log(`[Socket.IO] Client connected: ${socket.id}`);
  socket.on('disconnect', () => {});
});

// Core Security & Parsing Middleware
app.use(securityHeaders);
app.use(cors({
  origin: corsOriginValidator,
  methods: ['GET', 'POST', 'PUT', 'DELETE', 'OPTIONS'],
  allowedHeaders: ['Content-Type', 'Authorization', 'x-admin-key', 'x-guest-fingerprint'],
  credentials: true
}));
app.use(express.json({
  limit: '1mb',
  verify: (req, res, buf) => {
    req.rawBody = buf;
  }
}));
app.use(sanitizeMongoInput);
app.use('/api', publicApiLimiter);

// Hardened static downloads directory (no dotfiles, forced attachment + nosniff)
const downloadsDir = path.resolve(__dirname, '../downloads');
app.use('/api/downloads/file', express.static(downloadsDir, {
  dotfiles: 'deny',
  index: false,
  setHeaders: (res, filePath) => {
    res.setHeader('X-Content-Type-Options', 'nosniff');
    const safeName = sanitizeHeaderFilename(path.basename(filePath), 'SaveZonix_Download');
    res.setHeader('Content-Disposition', `attachment; filename="${safeName}"`);
  }
}));

// API Routes
app.use('/api/auth', authRoutes);
app.use('/api/app-config', configRoutes);
app.use('/api/admin', adminRoutes);
app.use('/api/payment', paymentRoutes);
app.post('/api/telemetry/record-download', downloadApiLimiter, requireAuthInPrivateMode, optionalAuth, adminRoutes.recordDownloadHandler);
app.use('/api/playlist', playlistRoutes);
app.use('/api/downloads', downloadsRoutes);
app.use('/api/plans', plansRoutes);
app.use('/api/feedback', feedbackRoutes);
app.use('/api/contact', contactRoutes);
app.use('/api/extension-updates.xml', extensionUpdatesRoutes);

// Minimal Public Health Check (no secret/cookie internals or error traces exposed)
const healthHandler = (req, res) => {
  const mediaResolver = require('./services/MediaResolver');
  res.json({
    status: 'ok',
    version: '2.6.4',
    uptime: Math.floor(process.uptime()),
    dbState: mongoose.connection.readyState === 1 ? 'connected' : 'disconnected',
    connectedClients: io.engine.clientsCount,
    mediaWarmup: {
      state: mediaResolver._warmupStatus?.state || 'idle',
      clients: mediaResolver._warmupStatus?.clients || ''
    },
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
  console.error('[API Server Error]', err);
  if (err.message === 'Origin not permitted by CORS policy') {
    return res.status(403).json({ success: false, message: 'CORS origin denied' });
  }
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

  server.listen(PORT, () => {
    console.log(`[SaveZonix Server] MERN Server running on http://localhost:${PORT}`);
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
      console.log(`[SaveZonix Server] Connected to MongoDB: ${MONGO_URI}`);
      try {
        const Plan = require('./models/Plan');
        const AppConfig = require('./models/AppConfig');
        const count = await Plan.countDocuments();
        if (count === 0) {
          console.log('[SaveZonix Server] Initializing default subscription plans...');
          const { seedPlansAndAdmin } = require('./seeds/seedDefaultPlans');
          await seedPlansAndAdmin();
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
}

module.exports = { app, server, io };
