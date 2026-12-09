const express = require('express');
const AppConfig = require('../models/AppConfig');
const { publicCache } = require('../utils/cache');
const { escapeXml, sanitizeHttpUrl } = require('../utils/sanitize');

const router = express.Router();
const DEFAULT_EXT_URL = 'https://savezonix-pro.vercel.app/SaveZonix-Extension.zip';

// GET /api/extension-updates.xml  Chromium Omaha Auto-Update Protocol (cached + XML-escaped)
router.get('/', async (req, res) => {
  try {
    const xml = await publicCache.getOrLoad(
      'extension:updates',
      async () => {
        const config = await AppConfig.findOne().lean();
        const version = escapeXml(String(config?.extensionVersion || '2.5.4').replace(/[^\w.-]/g, '').slice(0, 24) || '2.5.4');
        const safeUrl = sanitizeHttpUrl(config?.extensionDownloadUrl) || DEFAULT_EXT_URL;
        return `<?xml version="1.0" encoding="UTF-8"?>
<gupdate xmlns="http://www.google.com/update2/response" protocol="2.0">
  <app appid="savezonix-video-downloader">
    <updatecheck codebase="${escapeXml(safeUrl)}" version="${version}" status="ok" />
  </app>
</gupdate>`;
      },
      { ttlMs: 120 * 1000, staleTtlMs: 90 * 1000 }
    );

    res.set('Content-Type', 'text/xml; charset=utf-8');
    return res.send(xml);
  } catch {
    const fallbackXml = `<?xml version="1.0" encoding="UTF-8"?>
<gupdate xmlns="http://www.google.com/update2/response" protocol="2.0">
  <app appid="savezonix-video-downloader">
    <updatecheck codebase="${DEFAULT_EXT_URL}" version="2.5.4" status="ok" />
  </app>
</gupdate>`;
    res.set('Content-Type', 'text/xml; charset=utf-8');
    return res.send(fallbackXml);
  }
});

module.exports = router;
