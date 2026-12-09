const crypto = require('crypto');
const PlaylistQueue = require('../models/PlaylistQueue');
const mediaResolver = require('../services/MediaResolver');
const { evaluateContentPermission, logContentPolicyDecision } = require('../services/ContentPolicy');
const { validateExternalUrl } = require('../utils/ssrfGuard');
const { sanitizeHttpUrl } = require('../utils/sanitize');
const { getUserRole } = require('../middleware/auth');

function isPlaylistEntitled(req) {
  const user = req.authMeta?.user;
  const isAdmin = Boolean(user && getUserRole(user) === 'admin');
  if (isAdmin) return true;
  if (req.authMeta && typeof req.authMeta.playlistAllowed === 'boolean') {
    return req.authMeta.playlistAllowed;
  }
  return false;
}

function formatDuration(seconds) {
  if (!seconds || isNaN(seconds)) return '00:00';
  const sec = Math.floor(Number(seconds));
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = sec % 60;
  const pad = (n) => String(n).padStart(2, '0');
  return h > 0 ? `${pad(h)}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

function cleanMediaTitle(raw, fallback, maxLen = 300) {
  const cleaned = String(raw || '').replace(/^(?:\(\d+\)\s*)+/, '').trim();
  return (cleaned || fallback).slice(0, maxLen);
}

/**
 * POST /api/playlist/import-tab-queue
 * Called by Chrome Extension to sync live tab items
 */
async function importTabQueue(req, res) {
  try {
    if (!isPlaylistEntitled(req)) {
      return res.status(403).json({
        success: false,
        code: 'PLAYLIST_UPGRADE_REQUIRED',
        message: 'Playlist downloads require an eligible subscription plan.'
      });
    }

    const { title, url, author, items = [] } = req.body;
    if (!Array.isArray(items) || items.length === 0) {
      return res.status(400).json({ success: false, message: 'Queue items array is required.' });
    }

    if (url) {
      const urlCheck = await validateExternalUrl(url);
      if (!urlCheck.valid) {
        return res.status(400).json({ success: false, message: urlCheck.error });
      }
    }

    const queueKey = crypto.randomUUID().replace(/-/g, '');
    const isMix = (url || '').includes('list=RD') || (url || '').includes('start_radio=1');

    const formattedItems = items.slice(0, 500).map((it, idx) => {
      const videoId = String(it.videoId || it.id || '').replace(/[^a-zA-Z0-9_-]/g, '').slice(0, 32);
      return {
        index: Number(it.index) || idx + 1,
        videoId,
        title: cleanMediaTitle(it.title, `Track #${idx + 1}`, 300),
        author: String(it.author || author || 'YouTube').slice(0, 120),
        duration: typeof it.duration === 'number' ? formatDuration(it.duration) : String(it.duration || '00:00').slice(0, 20),
        durationSeconds: Math.max(0, parseInt(it.durationSeconds || '0', 10) || 0),
        thumbnailUrl: sanitizeHttpUrl(it.thumbnailUrl || it.thumbnail) || (videoId ? `https://i.ytimg.com/vi/${videoId}/hqdefault.jpg` : ''),
        isAvailable: true,
        availableQualities: ['4K', '2K', '1080p', '720p', 'MP3'],
        availableFormats: ['MP4', 'WebM', 'MP3', 'M4A']
      };
    });

    const queueDoc = new PlaylistQueue({
      queueKey,
      userId: req.authMeta?.user?._id || null,
      url: sanitizeHttpUrl(url) || '',
      title: cleanMediaTitle(title, 'YouTube Playlist', 200),
      author: String(author || 'YouTube').slice(0, 120),
      thumbnailUrl: formattedItems[0]?.thumbnailUrl || '',
      totalKnownVideos: isMix ? 400 : (formattedItems.length >= 25 ? formattedItems.length + 50 : formattedItems.length),
      isMix,
      hasMore: isMix || formattedItems.length >= 25,
      items: formattedItems
    });

    await queueDoc.save();

    return res.json({
      success: true,
      queueKey,
      count: formattedItems.length
    });
  } catch (err) {
    console.error('[PlaylistController] importTabQueue error:', err);
    return res.status(500).json({ success: false, message: 'Failed to import playlist queue' });
  }
}

/**
 * POST /api/playlist/load or GET/POST /api/playlist/fetch
 */
async function loadPlaylist(req, res) {
  try {
    const rawQueueKey = req.body?.queueKey || req.query?.queueKey;
    const url = String(req.body?.url || req.query?.url || '').trim();
    const userPermittedConfirmed = req.body?.userPermittedConfirmed === true;

    if (rawQueueKey) {
      const queueKey = String(rawQueueKey).trim();
      if (!/^[a-zA-Z0-9_-]{8,64}$/.test(queueKey)) {
        return res.status(400).json({ success: false, message: 'Invalid queueKey format.' });
      }
      const queueDoc = await PlaylistQueue.findOne({ queueKey }).lean();
      if (queueDoc) {
        if (queueDoc.userId) {
          const requesterId = req.user?.userId ? String(req.user.userId) : '';
          const isAdmin = req.user?.role === 'admin';
          if (!requesterId || (!isAdmin && String(queueDoc.userId) !== requesterId)) {
            return res.status(403).json({
              success: false,
              message: 'Forbidden: Playlist queue belongs to a different account.'
            });
          }
        }
        return res.json({
          success: true,
          id: queueDoc.queueKey,
          title: queueDoc.title,
          author: queueDoc.author,
          thumbnailUrl: queueDoc.thumbnailUrl,
          startIndex: 1,
          videoCount: queueDoc.items.length,
          totalKnownVideos: queueDoc.totalKnownVideos,
          hasMore: queueDoc.hasMore,
          isMix: queueDoc.isMix,
          videos: queueDoc.items
        });
      }
      if (req.method === 'GET' && !url) {
        return res.status(404).json({ success: false, message: 'Playlist queue not found or expired.' });
      }
    }

    if (req.method === 'GET') {
      return res.status(405).json({
        success: false,
        message: 'Use POST /api/playlist/load with userPermittedConfirmed or a valid queueKey.'
      });
    }

    if (!isPlaylistEntitled(req)) {
      return res.status(403).json({
        success: false,
        code: 'PLAYLIST_UPGRADE_REQUIRED',
        message: 'Playlist loading requires an eligible subscription plan.'
      });
    }

    if (!url) {
      return res.status(400).json({ success: false, message: 'Playlist URL or QueueKey is required.' });
    }

    const urlCheck = await validateExternalUrl(url, { resolveDns: true });
    if (!urlCheck.valid) {
      return res.status(400).json({ success: false, message: urlCheck.error });
    }

    const isMix = url.includes('list=RD') || url.includes('start_radio=1');
    const singleInfo = await mediaResolver.resolveVideo(urlCheck.url);

    const decision = evaluateContentPermission({
      userPermittedConfirmed,
      isCreativeCommons: Boolean(singleInfo?.isCreativeCommons),
      license: singleInfo?.license || ''
    });
    logContentPolicyDecision(decision);

    if (!decision.allowed) {
      return res.status(decision.status).json({
        success: false,
        code: 'CONTENT_PERMISSION_REQUIRED',
        message: decision.message
      });
    }

    return res.json({
      success: true,
      id: singleInfo.id,
      title: singleInfo.title,
      author: singleInfo.author,
      thumbnailUrl: singleInfo.thumbnailUrl,
      startIndex: 1,
      videoCount: 1,
      totalKnownVideos: isMix ? 25 : 1,
      hasMore: isMix,
      isMix: isMix,
      videos: [{
        index: 1,
        originalIndex: 1,
        videoId: singleInfo.id,
        title: singleInfo.title,
        author: singleInfo.author,
        durationSeconds: singleInfo.durationSeconds,
        formattedDuration: singleInfo.formattedDuration,
        thumbnailUrl: singleInfo.thumbnailUrl,
        url: singleInfo.url,
        isAvailable: true,
        availableQualities: singleInfo.availableQualities,
        availableFormats: singleInfo.availableFormats
      }]
    });

  } catch (err) {
    console.error('[PlaylistController] loadPlaylist error:', err);
    return res.status(500).json({ success: false, message: err.message || 'Failed to load playlist' });
  }
}

module.exports = {
  importTabQueue,
  loadPlaylist,
  fetchPlaylistQueue: loadPlaylist
};
