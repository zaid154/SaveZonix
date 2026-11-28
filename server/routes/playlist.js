const express = require('express');
const router = express.Router();
const { importTabQueue, loadPlaylist } = require('../controllers/playlistController');
const { downloadApiLimiter } = require('../middleware/rateLimiter');
const { requireAuthInPrivateMode } = require('../middleware/auth');
const { validateBody, playlistImportSchema } = require('../middleware/validate');

// Tab Queue Import from Chrome Extension
router.post('/import-tab-queue', downloadApiLimiter, requireAuthInPrivateMode, validateBody(playlistImportSchema), importTabQueue);

// Load and Fetch Playlist endpoints
router.post('/load', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);
router.get('/load', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);
router.post('/fetch', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);
router.get('/fetch', downloadApiLimiter, requireAuthInPrivateMode, loadPlaylist);

module.exports = router;
