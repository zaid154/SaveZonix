const express = require('express');
const router = express.Router();
const {
  startDownload,
  resolveMedia,
  streamDownload,
  proxyStream,
  getHistory,
  deleteHistoryItem,
  recordDownloadTelemetry,
  cancelDownload,
  cancelAllDownloads,
  getActiveDownloads
} = require('../controllers/downloadController');
const { enforceDownloadLimits } = require('../middleware/enforceDownloadLimits');
const { downloadApiLimiter } = require('../middleware/rateLimiter');
const { optionalAuth } = require('../middleware/auth');
const { validateBody, resolveUrlSchema, streamRequestSchema } = require('../middleware/validate');

// Resolve video/stream details and available qualities
router.post('/resolve', downloadApiLimiter, validateBody(resolveUrlSchema), resolveMedia);

// Cloud-safe streaming download (resolve + return signed URLs, strictly quota enforced)
router.post('/stream', downloadApiLimiter, validateBody(streamRequestSchema), enforceDownloadLimits, streamDownload);

// Proxy YouTube CDN stream to browser with mandatory signed token + SSRF checks
router.get('/proxy-stream', proxyStream);

// Start Turbo Download (disk-based, quota enforced)
router.post('/start', downloadApiLimiter, validateBody(streamRequestSchema), enforceDownloadLimits, startDownload);

// Fetch / Delete Download History scoped to verified owner
router.get('/history', optionalAuth, getHistory);
router.delete('/history/:id', optionalAuth, deleteHistoryItem);

// Telemetry & Cancel endpoints
router.post('/record', downloadApiLimiter, optionalAuth, recordDownloadTelemetry);
router.post('/cancel-all', optionalAuth, cancelAllDownloads);
router.post('/cancel/:id', optionalAuth, cancelDownload);
router.post('/cancel', optionalAuth, cancelDownload);
router.get('/active', optionalAuth, getActiveDownloads);

module.exports = router;
