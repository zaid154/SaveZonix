const express = require('express');
const router = express.Router();
const { importTabQueue, loadPlaylist } = require('../controllers/playlistController');
const { downloadApiLimiter } = require('../middleware/rateLimiter');
const { requireAuthInPrivateMode } = require('../middleware/auth');
const { enforceDownloadLimits } = require('../middleware/enforceDownloadLimits');
const { validateBody, playlistImportSchema, playlistLoadSchema } = require('../middleware/validate');

// Tab Queue Import from Chrome Extension (requires Private Mode auth + playlist entitlement)
router.post('/import-tab-queue', downloadApiLimiter, requireAuthInPrivateMode, enforceDownloadLimits, validateBody(playlistImportSchema), importTabQueue);

// Load and Fetch Playlist endpoints (POST validates body + checks limits/ContentPolicy; GET strictly looks up cached queueKey)
router.post('/load', downloadApiLimiter, requireAuthInPrivateMode, enforceDownloadLimits, validateBody(playlistLoadSchema), loadPlaylist);
router.get('/load', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);
router.post('/fetch', downloadApiLimiter, requireAuthInPrivateMode, enforceDownloadLimits, validateBody(playlistLoadSchema), loadPlaylist);
router.get('/fetch', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);

module.exports = router;
