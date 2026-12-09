const express = require('express');
const router = express.Router();
const {
  startDownload,
  resolveMedia,
  streamDownload,
  proxyStream,
  serveSignedMediaFile,
  getHistory,
  deleteHistoryItem,
  recordDownloadTelemetry,
  cancelDownload,
  cancelAllDownloads,
  getActiveDownloads
} = require('../controllers/downloadController');
const { enforceDownloadLimits } = require('../middleware/enforceDownloadLimits');
const { downloadApiLimiter } = require('../middleware/rateLimiter');
const { optionalAuth, requireAuthInPrivateMode } = require('../middleware/auth');
const { validateBody, resolveUrlSchema, streamRequestSchema, telemetryRecordSchema } = require('../middleware/validate');

// Resolve video/stream details and available qualities
router.post('/resolve', downloadApiLimiter, requireAuthInPrivateMode, validateBody(resolveUrlSchema), resolveMedia);

// Cloud-safe streaming download (resolve + return signed URLs, strictly quota enforced)
router.post('/stream', downloadApiLimiter, requireAuthInPrivateMode, validateBody(streamRequestSchema), enforceDownloadLimits, streamDownload);

// Proxy YouTube CDN stream to browser with mandatory signed token + SSRF checks
router.get('/proxy-stream', proxyStream);

// Signed disk media download route (HMAC token + owner/Private-Mode verification)
router.get('/media/:taskId/:filename', requireAuthInPrivateMode, optionalAuth, serveSignedMediaFile);

// Start Turbo Download (disk-based, quota enforced)
router.post('/start', downloadApiLimiter, requireAuthInPrivateMode, validateBody(streamRequestSchema), enforceDownloadLimits, startDownload);

// Fetch / Delete Download History scoped to verified owner
router.get('/history', requireAuthInPrivateMode, optionalAuth, getHistory);
router.delete('/history/:id', requireAuthInPrivateMode, optionalAuth, deleteHistoryItem);

// Telemetry & Cancel endpoints
router.post('/record', downloadApiLimiter, requireAuthInPrivateMode, optionalAuth, validateBody(telemetryRecordSchema), recordDownloadTelemetry);
router.post('/cancel-all', requireAuthInPrivateMode, optionalAuth, cancelAllDownloads);
router.post('/cancel/:id', requireAuthInPrivateMode, optionalAuth, cancelDownload);
router.post('/cancel', requireAuthInPrivateMode, optionalAuth, cancelDownload);
router.get('/active', requireAuthInPrivateMode, optionalAuth, getActiveDownloads);

module.exports = router;
