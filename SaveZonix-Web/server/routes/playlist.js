const express = require('express');
const router = express.Router();
const { importTabQueue, loadPlaylist } = require('../controllers/playlistController');
const { downloadApiLimiter } = require('../middleware/rateLimiter');
const { validateBody, playlistImportSchema } = require('../middleware/validate');

// Tab Queue Import from Chrome Extension
router.post('/import-tab-queue', downloadApiLimiter, validateBody(playlistImportSchema), importTabQueue);

// Load and Fetch Playlist endpoints
router.post('/load', downloadApiLimiter, loadPlaylist);
router.get('/load', downloadApiLimiter, loadPlaylist);
router.post('/fetch', downloadApiLimiter, loadPlaylist);
router.get('/fetch', downloadApiLimiter, loadPlaylist);

module.exports = router;
