const https = require('https');
const http = require('http');
const fs = require('fs');
const crypto = require('crypto');
const mongoose = require('mongoose');
const downloadManager = require('../services/DownloadManager');
const turboDownloader = require('../services/TurboDownloader');
const mediaResolver = require('../services/MediaResolver');
const ffmpegService = require('../services/FFmpegService');
const { evaluateContentPermission, logContentPolicyDecision } = require('../services/ContentPolicy');
const DownloadHistory = require('../models/DownloadHistory');
const { signStreamUrl, verifyStreamToken, verifyFileDownloadToken, signTaskRoomToken } = require('../utils/signedUrls');
const { recordUsageLog } = require('../middleware/enforceDownloadLimits');
const { getClientIp } = require('../middleware/auth');
const { ALLOWED_PROXY_HOSTS, validateExternalUrl, createPinnedLookup } = require('../utils/ssrfGuard');
const { escapeRegex, hashIpAddress, sanitizeHeaderFilename } = require('../utils/sanitize');
const { isPrivateMode } = require('../config/env');
const { adminCache } = require('../utils/cache');

function sanitizeFileName(name) {
  return sanitizeHeaderFilename(name, 'media_' + Date.now());
}

/**
 * POST /api/downloads/start
 */
async function startDownload(req, res) {
  try {
    const { url, quality = '1080p', resolution, format = 'mp4', userPermittedConfirmed = false } = req.body;
    const urlCheck = await validateExternalUrl(url, { resolveDns: true });
    if (!urlCheck.valid) {
      return res.status(400).json({ success: false, message: urlCheck.error });
    }

    let policyMeta = { isCreativeCommons: false, license: '' };
    if (userPermittedConfirmed !== true) {
      try {
        const meta = await mediaResolver.resolveVideo(urlCheck.url);
        policyMeta = { isCreativeCommons: Boolean(meta?.isCreativeCommons), license: meta?.license || '' };
      } catch {}
    }

    const decision = evaluateContentPermission({
      userPermittedConfirmed: userPermittedConfirmed === true,
      ...policyMeta
    });
    logContentPolicyDecision(decision);
    if (!decision.allowed) {
      return res.status(decision.status).json({
        success: false,
        code: 'CONTENT_PERMISSION_REQUIRED',
        message: decision.message
      });
    }

    const effectiveQuality = quality || resolution || format;
    const verifiedUser = req.authMeta?.user || req.user || null;
    const ownerId = verifiedUser?._id ? String(verifiedUser._id) : (verifiedUser?.userId ? String(verifiedUser.userId) : '');
    const taskId = crypto.randomUUID();
    const taskToken = signTaskRoomToken(taskId, ownerId, 120);

    if (req.authMeta) {
      await recordUsageLog(req.authMeta, {
        platform: 'YouTube',
        quality: effectiveQuality,
        format: format || 'mp4',
        fileSizeBytes: 0,
        status: 'completed'
      });
    }

    const downloadPromise = downloadManager.startDownload(urlCheck.url, effectiveQuality, verifiedUser, taskId);

    if (req.query?.sync === 'true') {
      const result = await downloadPromise;
      return res.json(result);
    }

    return res.json({
      success: true,
      message: 'Turbo download initiated.',
      taskId,
      taskToken,
      url: urlCheck.url,
      quality: effectiveQuality
    });
  } catch (err) {
    console.error('[DownloadController] startDownload error:', err);
    return res.status(500).json({ success: false, message: err.message || 'Download failed' });
  }
}

/**
 * POST /api/downloads/resolve
 */
async function resolveMedia(req, res) {
  try {
    const url = typeof req.body.url === 'string' ? req.body.url : '';
    const userPermittedConfirmed = req.body.userPermittedConfirmed === true;
    const urlCheck = await validateExternalUrl(url, { resolveDns: true });
    if (!urlCheck.valid) {
      return res.status(400).json({ success: false, message: urlCheck.error });
    }

    const metadata = await mediaResolver.resolveVideo(urlCheck.url);
    const decision = evaluateContentPermission({
      userPermittedConfirmed,
      isCreativeCommons: Boolean(metadata?.isCreativeCommons),
      license: metadata?.license || ''
    });
    logContentPolicyDecision(decision);

    if (!decision.allowed) {
      return res.status(decision.status).json({
        success: false,
        code: 'CONTENT_PERMISSION_REQUIRED',
        message: decision.message
      });
    }

    return res.json({ success: true, ...metadata });
  } catch (err) {
    console.error('[DownloadController] resolveMedia error:', err);
    return res.status(500).json({ success: false, message: err.message || 'Failed to resolve media' });
  }
}

/**
 * GET /api/downloads/history
 * Strictly scoped to authenticated user's own history OR current guest IP without leaking PII.
 */
async function getHistory(req, res) {
  try {
    if (req.authError) {
      return res.status(req.authError.status).json({
        success: false,
        code: req.authError.code,
        message: req.authError.error
      });
    }

    if (mongoose.connection.readyState !== 1) {
      return res.json({
        success: true,
        total: 0,
        page: 1,
        limit: 25,
        history: [],
        dbOffline: true
      });
    }

    const page = Math.max(1, parseInt(req.query.page || '1', 10) || 1);
    const limit = Math.min(100, Math.max(1, parseInt(req.query.limit || '25', 10) || 25));
    const safeSearch = escapeRegex(String(req.query.search || ''), 80);

    const clientIpHash = hashIpAddress(getClientIp(req));
    const conditions = [];

    if (req.user) {
      const userIdStr = String(req.user.userId);
      const idVariants = [userIdStr];
      if (mongoose.Types.ObjectId.isValid(userIdStr)) {
        idVariants.push(new mongoose.Types.ObjectId(userIdStr));
      }
      conditions.push({
        userId: { $in: idVariants }
      });
    } else {
      conditions.push({
        userId: null,
        downloadType: 'guest',
        ipAddress: clientIpHash
      });
    }

    if (safeSearch) {
      conditions.push({
        $or: [
          { platform: { $regex: safeSearch, $options: 'i' } },
          { quality: { $regex: safeSearch, $options: 'i' } },
          { format: { $regex: safeSearch, $options: 'i' } }
        ]
      });
    }

    const query = conditions.length === 1 ? conditions[0] : { $and: conditions };

    const total = await DownloadHistory.countDocuments(query);
    let findQuery = DownloadHistory.find(query)
      .sort({ createdAt: -1 })
      .skip((page - 1) * limit)
      .limit(limit);

    if (!req.user) {
      findQuery = findQuery.select('-ipAddress -userId');
    }

    const history = await findQuery.lean();

    return res.json({
      success: true,
      total,
      page,
      limit,
      history
    });
  } catch (err) {
    console.error('[DownloadController] getHistory error:', err);
    return res.status(500).json({ success: false, message: 'Failed to retrieve download history' });
  }
}

/**
 * DELETE /api/downloads/history/:id
 * Verifies ownership before deletion.
 */
async function deleteHistoryItem(req, res) {
  try {
    const { id } = req.params;
    if (!mongoose.Types.ObjectId.isValid(id)) {
      return res.status(400).json({ success: false, message: 'Invalid history item ID' });
    }

    const item = await DownloadHistory.findById(id);
    if (!item) {
      return res.status(404).json({ success: false, message: 'History item not found' });
    }

    const isAdmin = req.user && req.user.role === 'admin';
    if (!isAdmin) {
      if (req.user) {
        const ownsById = item.userId && String(item.userId) === String(req.user.userId);
        if (!ownsById) {
          return res.status(403).json({ success: false, message: 'Forbidden: You do not own this download record' });
        }
      } else {
        const clientIpHash = hashIpAddress(getClientIp(req));
        const ownsGuest = item.userId === null && item.downloadType === 'guest' && item.ipAddress === clientIpHash;
        if (!ownsGuest) {
          return res.status(403).json({ success: false, message: 'Authentication required to delete this record' });
        }
      }
    }

    await DownloadHistory.findByIdAndDelete(id);
    adminCache.invalidate('admin:stats');
    return res.json({ success: true, message: 'Item deleted from history.' });
  } catch (err) {
    return res.status(500).json({ success: false, message: 'Failed to delete history item' });
  }
}

/**
 * POST /api/downloads/record (telemetry)
 * Minimal privacy telemetry: stores only userId, platform, quality, format, counters, and HMAC-hashed IP (never URLs/titles/filenames).
 */
async function recordDownloadTelemetry(req, res) {
  try {
    if (mongoose.connection.readyState !== 1) {
      return res.json({ success: true, skippedDbOffline: true });
    }
    const body = req.body || {};
    const clientIpHash = hashIpAddress(getClientIp(req));
    const isAuthed = Boolean(req.user);
    const downloadType = isAuthed
      ? (req.user.role === 'admin' ? 'admin' : 'user')
      : 'guest';

    const doc = new DownloadHistory({
      taskId: typeof body.taskId === 'string' ? body.taskId.slice(0, 80) : null,
      downloadType,
      downloadSource: body.downloadSource === 'extension' ? 'extension' : (body.downloadSource === 'desktop' ? 'desktop' : 'web'),
      source: body.source === 'extension' ? 'extension' : 'web',
      platform: String(body.platform || 'YouTube').slice(0, 40),
      quality: String(body.quality || '720p').slice(0, 24),
      fileSize: Math.max(0, Number(body.fileSize) || 0),
      downloadSpeedMBps: Math.max(0, Number(body.downloadSpeedMBps) || 0),
      peakSpeedMBps: Math.max(0, Number(body.peakSpeedMBps) || 0),
      format: String(body.format || 'mp4').toLowerCase().replace(/[^a-z0-9]/g, '').slice(0, 12) || 'mp4',
      status: ['Completed', 'Failed', 'Downloading', 'Corrupted', 'Cancelled'].includes(body.status) ? body.status : 'Completed',
      userId: isAuthed ? req.user.userId : null,
      ipAddress: clientIpHash
    });

    await doc.save();
    adminCache.invalidate('admin:stats');
    adminCache.invalidate('admin:diagnostics');
    return res.json({ success: true, id: doc._id });
  } catch (err) {
    return res.status(500).json({ success: false, message: 'Failed to record download telemetry' });
  }
}

/**
 * POST /api/downloads/stream
 * Resolves media and returns HMAC-signed stream URLs (cloud-safe, quota enforced)
 */
async function streamDownload(req, res) {
  try {
    const url = typeof req.body.url === 'string' ? req.body.url : '';
    const quality = String(req.body.quality || '1080p');
    const userPermittedConfirmed = req.body.userPermittedConfirmed === true;
    const urlCheck = await validateExternalUrl(url, { resolveDns: true });
    if (!urlCheck.valid) {
      return res.status(400).json({ success: false, message: urlCheck.error });
    }

    const streamData = await mediaResolver.resolveSpecificStream(urlCheck.url, quality);
    const decision = evaluateContentPermission({
      userPermittedConfirmed,
      isCreativeCommons: Boolean(streamData?.isCreativeCommons),
      license: streamData?.license || ''
    });
    logContentPolicyDecision(decision);

    if (!decision.allowed) {
      return res.status(decision.status).json({
        success: false,
        code: 'CONTENT_PERMISSION_REQUIRED',
        message: decision.message
      });
    }

    const safeTitle = sanitizeFileName(streamData.title);

    const targetUrl = streamData.type === 'audio' ? streamData.stream.url : streamData.videoStream.url;
    const hasAudio = streamData.videoStream?.hasAudio || false;
    const boundAudioUrl = (streamData.type === 'video' && !hasAudio && streamData.audioStream?.url)
      ? streamData.audioStream.url
      : '';
    const signedData = signStreamUrl(targetUrl, quality, 15, boundAudioUrl);

    if (req.authMeta) {
      await recordUsageLog(req.authMeta, {
        platform: streamData.platform || 'YouTube',
        quality,
        format: streamData.type === 'audio' ? 'mp3' : 'mp4',
        fileSizeBytes: streamData.sizeBytes || streamData.videoSize || 0,
        status: 'completed'
      });
    }

    const quotaMeta = req.authMeta ? {
      dailyLimit: req.authMeta.dailyLimit,
      remainingToday: Math.max(0, req.authMeta.remainingToday - 1),
      planName: req.authMeta.planName,
      resetsAt: req.authMeta.resetsAt
    } : null;

    if (streamData.type === 'audio') {
      return res.json({
        success: true,
        type: 'audio',
        title: streamData.title,
        fileName: `${safeTitle}.mp3`,
        streamUrl: streamData.stream.url,
        sizeBytes: streamData.sizeBytes,
        mimeType: streamData.stream.mimeType || 'audio/mp4',
        signedToken: signedData.token,
        quota: quotaMeta
      });
    } else {
      return res.json({
        success: true,
        type: 'video',
        title: streamData.title,
        fileName: `${safeTitle}.mp4`,
        videoStreamUrl: streamData.videoStream.url,
        audioStreamUrl: streamData.audioStream?.url || null,
        videoSize: parseInt(streamData.videoStream.contentLength || '0', 10),
        audioSize: parseInt(streamData.audioStream?.contentLength || '0', 10),
        needsMuxing: !hasAudio && !!streamData.audioStream?.url,
        mimeType: streamData.videoStream.mimeType || 'video/mp4',
        signedToken: signedData.token,
        quota: quotaMeta
      });
    }
  } catch (err) {
    console.error('[DownloadController] streamDownload error:', err);
    return res.status(500).json({ success: false, message: err.message || 'Failed to prepare stream' });
  }
}

/**
 * Helper to pipe a remote stream from allowed CDN edges with redirect target SSRF re-validation.
 */
async function pipeRemoteStream(targetUrl, req, res, fileName, redirectCount = 0) {
  if (redirectCount > 5) {
    if (!res.headersSent) {
      return res.status(502).json({ success: false, message: 'Too many redirects from CDN edge' });
    }
    return;
  }

  const check = await validateExternalUrl(targetUrl, {
    allowedHosts: ALLOWED_PROXY_HOSTS,
    resolveDns: true
  });
  if (!check.valid) {
    if (!res.headersSent) {
      return res.status(403).json({ success: false, message: check.error || 'Redirect target forbidden' });
    }
    return;
  }

  const parsedUrl = check.parsed;
  const client = parsedUrl.protocol === 'https:' ? https : http;
  const reqHeaders = {
    'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36',
    'Accept': '*/*',
    'Accept-Encoding': 'identity',
    'Connection': 'keep-alive'
  };

  if (req.headers.range) {
    reqHeaders['Range'] = req.headers.range;
  }

  const proxyReq = client.request({
    hostname: parsedUrl.hostname,
    port: parsedUrl.port || (parsedUrl.protocol === 'https:' ? 443 : 80),
    path: parsedUrl.pathname + parsedUrl.search,
    method: 'GET',
    lookup: createPinnedLookup(check.addresses, parsedUrl.hostname),
    headers: reqHeaders
  }, (proxyRes) => {
    if ([301, 302, 303, 307, 308].includes(proxyRes.statusCode) && proxyRes.headers.location) {
      proxyRes.resume();
      let nextUrl;
      try {
        nextUrl = new URL(proxyRes.headers.location, check.url).toString();
      } catch {
        if (!res.headersSent) {
          return res.status(502).json({ success: false, message: 'Invalid redirect URL from CDN' });
        }
        return;
      }
      return pipeRemoteStream(nextUrl, req, res, fileName, redirectCount + 1);
    }

    const safeName = sanitizeHeaderFilename(fileName, 'SaveZonix_Media.mp4');
    const asciiFilename = safeName.replace(/[^\x20-\x7E]/g, '_');
    res.setHeader('Content-Disposition', `attachment; filename="${asciiFilename}"; filename*=UTF-8''${encodeURIComponent(safeName)}`);
    res.setHeader('Content-Type', proxyRes.headers['content-type'] || 'application/octet-stream');
    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('Access-Control-Expose-Headers', 'Content-Disposition, Content-Length, Content-Range');

    if (proxyRes.headers['content-length']) {
      res.setHeader('Content-Length', proxyRes.headers['content-length']);
    }
    if (proxyRes.headers['content-range']) {
      res.setHeader('Content-Range', proxyRes.headers['content-range']);
    }
    if (proxyRes.headers['accept-ranges']) {
      res.setHeader('Accept-Ranges', proxyRes.headers['accept-ranges']);
    }

    res.status(proxyRes.statusCode);
    proxyRes.pipe(res);
  });

  proxyReq.on('error', (err) => {
    console.error('[ProxyStream] Remote request error:', err.message);
    if (!res.headersSent) {
      res.status(502).json({ success: false, message: 'Failed to stream from CDN edge' });
    }
  });

  proxyReq.setTimeout(30000, () => {
    proxyReq.destroy(new Error('Connection timed out connecting to remote CDN'));
  });

  req.on('close', () => {
    proxyReq.destroy();
  });

  proxyReq.end();
}

/**
 * GET /api/downloads/proxy-stream
 * Enforces mandatory signed token, strict hostname matching, DNS SSRF checks, and safe Content-Disposition headers.
 */
async function proxyStream(req, res) {
  try {
    const streamUrl = typeof req.query.url === 'string' ? req.query.url : '';
    const audioUrl = typeof req.query.audioUrl === 'string' ? req.query.audioUrl : '';
    const quality = typeof req.query.quality === 'string' ? req.query.quality : '1080p';
    const token = typeof req.query.token === 'string' ? req.query.token : '';

    let rawFilename = 'download';
    try {
      rawFilename = req.query.filename ? decodeURIComponent(String(req.query.filename)) : 'download';
    } catch {
      rawFilename = String(req.query.filename || 'download');
    }
    const fileName = sanitizeHeaderFilename(rawFilename, 'SaveZonix_Media.mp4');

    if (!streamUrl) {
      return res.status(400).json({ success: false, message: 'Stream URL is required' });
    }

    const urlCheck = await validateExternalUrl(streamUrl, {
      allowedHosts: ALLOWED_PROXY_HOSTS,
      resolveDns: true
    });
    if (!urlCheck.valid) {
      return res.status(403).json({ success: false, message: urlCheck.error || 'Proxy not allowed for this domain' });
    }

    if (audioUrl) {
      const audioCheck = await validateExternalUrl(audioUrl, {
        allowedHosts: ALLOWED_PROXY_HOSTS,
        resolveDns: true
      });
      if (!audioCheck.valid) {
        return res.status(403).json({ success: false, message: audioCheck.error || 'Audio proxy domain forbidden' });
      }
    }

    // Mandatory cryptographic stream signature check (prevents paywall & quota bypass + open proxy abuse)
    const verification = verifyStreamToken(streamUrl, quality, token, audioUrl);
    if (!verification.valid) {
      return res.status(403).json({
        success: false,
        code: 'INVALID_STREAM_SIGNATURE',
        message: verification.error || 'Valid signed stream token is required.'
      });
    }

    if (audioUrl) {
      try {
        return await ffmpegService.muxStreamToResponse(streamUrl, audioUrl, res, fileName);
      } catch (muxErr) {
        if (res.headersSent) return;
        console.warn('[ProxyStream] On-the-fly muxing failed, falling back to direct stream:', muxErr.message);
      }
    }

    await pipeRemoteStream(streamUrl, req, res, fileName, 0);
  } catch (err) {
    console.error('[ProxyStream] Error:', err);
    if (!res.headersSent) {
      res.status(500).json({ success: false, message: 'Proxy stream failed' });
    }
  }
}

/**
 * GET /api/downloads/media/:taskId/:filename
 * Serves user-requested disk downloads using strict path containment + HMAC token + ownership checks.
 */
async function serveSignedMediaFile(req, res) {
  try {
    const taskId = String(req.params.taskId || '').trim();
    const rawFile = String(req.params.filename || '').trim();
    const token = typeof req.query.token === 'string' ? req.query.token.trim() : '';

    let fileName = rawFile;
    try {
      fileName = decodeURIComponent(rawFile);
    } catch {}

    const verification = verifyFileDownloadToken(taskId, fileName, token);
    if (!verification.valid) {
      return res.status(403).json({
        success: false,
        code: 'INVALID_MEDIA_TOKEN',
        message: verification.error || 'Invalid or expired download link.'
      });
    }

    if (verification.ownerId) {
      const isOwner = req.user && (String(req.user.userId) === verification.ownerId || req.user.role === 'admin');
      if (!isOwner) {
        return res.status(403).json({ success: false, message: 'Forbidden: Download belongs to a different user.' });
      }
    } else if (isPrivateMode() && !req.user) {
      return res.status(401).json({ success: false, message: 'Authentication required in private mode.' });
    }

    const resolvedPath = downloadManager.resolveSignedMediaPath(taskId, fileName);
    if (!fs.existsSync(resolvedPath)) {
      return res.status(404).json({ success: false, message: 'Media file not found or expired.' });
    }

    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('Cache-Control', 'private, no-store');
    const safeDisposition = sanitizeHeaderFilename(fileName, 'SaveZonix_Media.mp4');
    res.setHeader('Content-Disposition', `attachment; filename="${safeDisposition}"`);
    return res.sendFile(resolvedPath);
  } catch (err) {
    return res.status(400).json({ success: false, message: err.message || 'Invalid media download request' });
  }
}

module.exports = {
  startDownload,
  resolveMedia,
  streamDownload,
  proxyStream,
  serveSignedMediaFile,
  getHistory,
  deleteHistoryItem,
  recordDownloadTelemetry,
  cancelDownload: (req, res) => {
    const targetId = String(req.params.id || req.body?.taskId || '').trim();
    if (!targetId) {
      return res.status(400).json({ success: false, message: 'Task ID is required.' });
    }
    const cancelled = turboDownloader.cancelDownload(targetId, req.user);
    return res.json({ success: true, cancelled });
  },
  cancelAllDownloads: (req, res) => {
    const count = turboDownloader.cancelAllDownloads(req.user);
    return res.json({ success: true, cancelledCount: count });
  },
  getActiveDownloads: (req, res) => {
    const active = turboDownloader.getActiveDownloadsForUser(req.user);
    return res.json({ success: true, active });
  }
};
