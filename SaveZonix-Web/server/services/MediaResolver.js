const path = require('path');
try { require('../patch-ytdl'); } catch {}
const { Ytdl, chooseFormat, Client } = require('@distube/ytdl-core');
const { ResilientCache } = require('../utils/cache');
const { isBlockedHostname, safeExternalFetch } = require('../utils/ssrfGuard');

const INFO_CACHE_TTL_MS = 2 * 60 * 1000;
const INFO_CACHE_STALE_MS = 90 * 1000;
const INFO_CACHE_MAX = 60;
const WARMUP_VIDEO_URL = 'https://www.youtube.com/watch?v=jNQXAC9IVRw';

class MediaResolver {
    constructor() {
        const envCookie = this._normalizeCookie(process.env.YOUTUBE_COOKIE || '');
        const isCloudDatacenter = Boolean(process.env.RENDER || process.env.RENDER_SERVICE_ID);
        this._cookieValue = envCookie;
        this._cookieSource = envCookie ? 'env' : 'none';
        this._infoCache = new ResilientCache({
            name: 'media-info',
            maxEntries: INFO_CACHE_MAX,
            defaultTtlMs: INFO_CACHE_TTL_MS,
            defaultStaleTtlMs: INFO_CACHE_STALE_MS,
            jitterRatio: 0.15
        });
        this._inFlightFetches = new Map();
        this._recentSteps = [];
        this._nextFetchId = 1;
        this._warmupPromise = null;
        this._iosCooldownUntil = 0;
        this._lastPlayerErrorDetail = '';
        this._clientsLabel = isCloudDatacenter ? 'ios,web_creator,mweb' : 'visionos,web_creator,mweb';
        this._warmupStatus = { state: 'idle', clients: this._clientsLabel, ms: 0, error: null };

        // VisionOS returns slow 403s on cloud datacenter IPs; WebCreator matches Chrome cookie UA
        this.ytdl = new Ytdl({
            clients: isCloudDatacenter ? [Client.WebCreator, Client.Mweb] : [Client.VisionOS, Client.WebCreator, Client.Mweb],
            cookie: envCookie || undefined,
            fetch: this._createPatchedFetch(),
            timeoutMs: 60000
        });
        this.ytdlVisionOS = this.ytdl;
        this.ytdlFast = this.ytdl;
    }

    _normalizeCookie(raw) {
        if (typeof raw !== 'string') return '';
        let cleaned = raw.trim().replace(/^cookie:\s*/i, '').trim();
        if (!cleaned) return '';
        if (!cleaned.includes('\t') && cleaned.includes('\n')) {
            cleaned = cleaned
                .split(/\r?\n/)
                .map(line => line.trim().replace(/;+$/, ''))
                .filter(Boolean)
                .join('; ');
        }
        return cleaned;
    }

    _toCookieHeader(raw) {
        const cleaned = this._normalizeCookie(raw);
        if (!cleaned) return '';
        if (!cleaned.includes('\t')) return cleaned;
        const pairs = [];
        for (const rawLine of cleaned.split(/\r?\n/u)) {
            const line = rawLine.startsWith('#HttpOnly_') ? rawLine.slice('#HttpOnly_'.length) : rawLine;
            if (!line.trim() || line.startsWith('#')) continue;
            const [domain, , , , , name, value] = line.split('\t');
            if (!domain || !name || value === undefined) continue;
            const host = domain.replace(/^\./u, '').toLowerCase();
            if (host === 'youtube.com' || host.endsWith('.youtube.com')) {
                pairs.push(`${name}=${value}`);
            }
        }
        return pairs.join('; ');
    }

    getCookieMeta() {
        const header = this._toCookieHeader(this._cookieValue);
        return {
            source: this._cookieSource,
            hasCookie: Boolean(header),
            length: this._cookieValue.length,
            hasSAPISID: header.includes('SAPISID') || header.includes('__Secure-3PAPISID'),
            hasLOGIN_INFO: header.includes('LOGIN_INFO')
        };
    }

    /**
     * Hot-swaps the active YouTube cookie at runtime (Admin DB -> fallback to ENV) without restart.
     */
    setCookie(rawCookie, { source = 'admin_db', reWarm = false } = {}) {
        const cleaned = this._normalizeCookie(rawCookie);
        const envFallback = this._normalizeCookie(process.env.YOUTUBE_COOKIE || '');
        const effective = cleaned || envFallback;
        const effectiveSource = cleaned ? source : (envFallback ? 'env' : 'none');

        this.ytdl.setCookie(effective || undefined);
        this._cookieValue = effective;
        this._cookieSource = effectiveSource;
        this._infoCache.clear();
        this._iosCooldownUntil = 0;
        this._lastPlayerErrorDetail = '';
        this._warmupPromise = null;
        this._warmupStatus = { state: 'idle', clients: this._clientsLabel, ms: 0, error: null };

        if (reWarm) {
            this.warmup().catch(() => {});
        }
        return this.getCookieMeta();
    }

    /**
     * Verifies directly against youtube.com ytcfg.LOGGED_IN (~0.4s) whether YouTube
     * treats the provided/active cookie as a signed-in session.
     */
    async verifyCookieSession(rawCookie = null) {
        const target = rawCookie !== null ? this._normalizeCookie(rawCookie) : this._cookieValue;
        const header = this._toCookieHeader(target);
        if (!header) {
            return { ok: false, loggedIn: false, reason: 'No YouTube cookie configured.' };
        }
        if (!header.includes('SAPISID') && !header.includes('__Secure-3PAPISID')) {
            return { ok: false, loggedIn: false, reason: 'Cookie is missing SAPISID or __Secure-3PAPISID.' };
        }
        try {
            const res = await fetch('https://www.youtube.com/', {
                headers: {
                    Cookie: header,
                    'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36'
                },
                signal: AbortSignal.timeout(8000)
            });
            if (!res.ok) {
                return { ok: false, loggedIn: false, reason: `YouTube returned HTTP ${res.status}` };
            }
            const html = await res.text();
            const loggedInTrue = /"LOGGED_IN"\s*:\s*true/.test(html);
            const loggedInFalse = /"LOGGED_IN"\s*:\s*false/.test(html);
            if (loggedInTrue) {
                return { ok: true, loggedIn: true, reason: 'Active signed-in YouTube session confirmed.' };
            }
            if (loggedInFalse) {
                return { ok: false, loggedIn: false, reason: 'YouTube treats this cookie as signed out (LOGGED_IN: false). Export a fresh one from incognito.' };
            }
            return { ok: false, loggedIn: false, reason: 'Could not detect LOGGED_IN session flag in YouTube response.' };
        } catch (err) {
            return { ok: false, loggedIn: false, reason: err.message || 'Session verification request failed.' };
        }
    }

    _shortUrlTag(urlStr, init) {
        try {
            const u = new URL(urlStr);
            if (u.pathname.includes('/s/player/') && u.pathname.endsWith('/base.js')) return 'base.js';
            if (u.pathname.includes('/youtubei/v1/')) {
                const ep = u.pathname.split('/youtubei/v1/')[1] || '';
                const clientId = init?.headers?.['X-YouTube-Client-Name'] || init?.headers?.['x-youtube-client-name'];
                return clientId ? `v1/${ep}#${clientId}` : `v1/${ep}`;
            }
            if (u.pathname === '/' || u.pathname === '') return `${u.hostname}/`;
            const seg = u.pathname.split('/').filter(Boolean).slice(-1)[0] || u.pathname;
            return seg.slice(0, 24);
        } catch {
            return String(urlStr).slice(0, 24);
        }
    }

    /**
     * Patches YouTube player JS (e.g. b485e332) where ytdl-core's stripped solver AST
     * lacks Object.prototype inheritance setup for addOnDisposeCallback, and tracks fetch latencies.
     */
    _createPatchedFetch() {
        return async (input, init) => {
            const urlStr = typeof input === 'string' ? input : (input?.url || String(input));
            const tag = this._shortUrlTag(urlStr, init);
            const id = this._nextFetchId++;
            const startedAt = Date.now();
            this._inFlightFetches.set(id, { tag, startedAt });
            let status = 'err';
            try {
                const res = await safeExternalFetch(input, init);
                status = res.status;
                if (!res.ok && urlStr.includes('/youtubei/v1/player')) {
                    const preview = await res.clone().text().then(t => t.replace(/\s+/g, ' ').slice(0, 140)).catch(() => '');
                    if (preview) {
                        this._lastPlayerErrorDetail = `${tag}=${res.status}:${preview}`;
                        console.warn(`[MediaResolver] ${tag} HTTP ${res.status}:`, preview);
                    }
                }
                if (urlStr.includes('/s/player/') && urlStr.includes('/base.js') && res.ok) {
                    let body = await res.text();
                    if (body.includes('addOnDisposeCallback')) {
                        const patch = 'var __szPatch=Object.defineProperty(Object.prototype,"addOnDisposeCallback",{value:function(){},configurable:true,writable:true});';
                        body = body.includes('var window=this;')
                            ? body.replace('var window=this;', `var window=this;${patch}`)
                            : `${patch}${body}`;
                    }
                    const headers = new Headers(res.headers);
                    headers.delete('content-length');
                    headers.delete('content-encoding');
                    return new Response(body, {
                        status: res.status,
                        statusText: res.statusText,
                        headers
                    });
                }
                return res;
            } catch (err) {
                status = err?.name === 'AbortError' ? 'abort' : 'err';
                throw err;
            } finally {
                const elapsed = Date.now() - startedAt;
                this._inFlightFetches.delete(id);
                this._recentSteps.push({ t: startedAt, label: `${tag}:${status}(${elapsed}ms)` });
                if (this._recentSteps.length > 20) this._recentSteps.shift();
            }
        };
    }

    async _probeRangePlayable(streamUrl, ua = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36') {
        if (!streamUrl) return { ok: false, status: 0 };
        try {
            const res = await safeExternalFetch(streamUrl, {
                headers: { 'User-Agent': ua, Range: 'bytes=0-63' },
                signal: AbortSignal.timeout(3000)
            });
            res.body?.cancel().catch(() => {});
            return { ok: res.status === 200 || res.status === 206, status: res.status };
        } catch {
            return { ok: false, status: 0 };
        }
    }

    async _resolveViaIOS(cleanUrl) {
        const match = cleanUrl.match(/(?:watch\?v=|shorts\/|youtu\.be\/)([a-zA-Z0-9_-]{11})/);
        if (!match) return null;
        const videoId = match[1];
        const iosUa = 'com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_3_2 like Mac OS X;)';
        const res = await fetch('https://www.youtube.com/youtubei/v1/player?prettyPrint=false', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'User-Agent': iosUa,
                'X-YouTube-Client-Name': '5',
                'X-YouTube-Client-Version': '20.10.4',
                Origin: 'https://www.youtube.com'
            },
            body: JSON.stringify({
                context: {
                    client: {
                        clientName: 'IOS',
                        clientVersion: '20.10.4',
                        deviceMake: 'Apple',
                        deviceModel: 'iPhone16,2',
                        osName: 'iPhone',
                        osVersion: '18.3.2.22D82',
                        hl: 'en',
                        gl: 'US'
                    }
                },
                videoId,
                contentCheckOk: true,
                racyCheckOk: true
            }),
            signal: AbortSignal.timeout(4500)
        });
        if (!res.ok) {
            throw new Error(`IOS HTTP ${res.status}`);
        }
        const data = await res.json();
        if (data?.playabilityStatus?.status !== 'OK') {
            throw new Error(`IOS ${data?.playabilityStatus?.status || 'UNPLAYABLE'}: ${data?.playabilityStatus?.reason || ''}`.trim());
        }
        const raw = [...(data?.streamingData?.formats || []), ...(data?.streamingData?.adaptiveFormats || [])];
        const formats = raw.filter(f => Boolean(f.url)).map(f => ({
            itag: f.itag,
            qualityLabel: f.qualityLabel,
            audioBitrate: f.averageBitrate ? Math.round(f.averageBitrate / 1000) : (f.bitrate ? Math.round(f.bitrate / 1000) : undefined),
            mimeType: f.mimeType,
            contentLength: f.contentLength,
            hasVideo: Boolean(f.qualityLabel || f.mimeType?.startsWith('video/')),
            hasAudio: Boolean(f.audioQuality || f.audioSampleRate || f.mimeType?.startsWith('audio/') || (f.mimeType?.includes('mp4') && f.audioChannels)),
            url: f.url
        }));
        if (formats.length === 0) {
            throw new Error('IOS returned 0 direct URLs');
        }
        const sample = formats.find(f => f.hasVideo) || formats[0];
        const rangeProbe = await this._probeRangePlayable(sample.url);
        if (!rangeProbe.ok) {
            throw new Error(`IOS stream blocked (Range HTTP ${rangeProbe.status})`);
        }
        const vd = data.videoDetails || {};
        return {
            videoDetails: {
                videoId: vd.videoId || videoId,
                video_url: `https://www.youtube.com/watch?v=${videoId}`,
                title: vd.title || 'YouTube Video',
                author: { name: vd.author || 'YouTube Creator' },
                lengthSeconds: vd.lengthSeconds || '0',
                thumbnails: vd.thumbnail?.thumbnails || []
            },
            formats
        };
    }

    async testAllClients(videoId = 'jNQXAC9IVRw') {
        const cleanUrl = `https://www.youtube.com/watch?v=${videoId}`;
        const results = [];

        // 1. IOS fast direct client
        const iosStart = Date.now();
        try {
            const iosInfo = await this._resolveViaIOS(cleanUrl);
            results.push({ client: 'ios', ok: true, ms: Date.now() - iosStart, formatsCount: iosInfo.formats.length, rangeStatus: 206 });
        } catch (err) {
            results.push({ client: 'ios', ok: false, ms: Date.now() - iosStart, formatsCount: 0, error: err.message });
        }

        // 2. ytdl-core clients individually
        const candidates = [Client.WebCreator, Client.Mweb, Client.WebEmbedded, Client.Tv];
        for (const client of candidates) {
            const st = Date.now();
            if (client === Client.WebCreator && !this._cookieValue) {
                results.push({ client, ok: false, ms: 0, formatsCount: 0, error: 'Skipped (requires cookie)' });
                continue;
            }
            const ctrl = new AbortController();
            const timer = setTimeout(() => ctrl.abort(), 10000);
            try {
                const probeYtdl = new Ytdl({
                    clients: [client],
                    cookie: this._cookieValue || undefined,
                    fetch: this._createPatchedFetch(),
                    timeoutMs: 10000
                });
                const info = await probeYtdl.getInfo(cleanUrl, { signal: ctrl.signal });
                const playable = (info.formats || []).filter(f => Boolean(f.url));
                const sample = playable.find(f => f.hasVideo) || playable[0];
                const range = sample ? await this._probeRangePlayable(sample.url) : { ok: false, status: 0 };
                results.push({
                    client,
                    ok: playable.length > 0 && range.ok,
                    ms: Date.now() - st,
                    formatsCount: playable.length,
                    rangeStatus: range.status,
                    error: range.ok ? undefined : `Stream Range HTTP ${range.status}`
                });
            } catch (err) {
                const att = Array.isArray(err?.attempts)
                    ? err.attempts.map(a => `${a.signedIn ? 'auth' : 'anon'}=${a.code || a.reason}`).join(', ')
                    : '';
                results.push({
                    client,
                    ok: false,
                    ms: Date.now() - st,
                    formatsCount: 0,
                    error: att ? `${err.message} [${att}]` : err.message
                });
            } finally {
                clearTimeout(timer);
            }
        }
        return results;
    }

    _safeChooseFormat(formats, options) {
        if (!Array.isArray(formats) || formats.length === 0) return null;
        try {
            return chooseFormat(formats, options);
        } catch {
            return null;
        }
    }

    /**
     * Pre-warms player AST solver, BotGuard PoToken worker, and signed-in YouTube session
     * once at server startup so user requests resolve in ~1-3s instead of cold-starting on 0.1 vCPU.
     */
    warmup() {
        if (this._warmupPromise) return this._warmupPromise;
        const start = Date.now();
        this._warmupStatus = { state: 'running', clients: this._clientsLabel, ms: 0, error: null };
        console.log(`[MediaResolver] Starting background extractor warmup (${this._clientsLabel})...`);
        this._warmupPromise = this._getYtdlInfo(WARMUP_VIDEO_URL, 55000, { skipCache: true })
            .then(() => {
                const ms = Date.now() - start;
                this._warmupStatus = { state: 'ready', clients: this._clientsLabel, ms, error: null };
                console.log(`[MediaResolver] Warmup completed cleanly in ${ms}ms`);
            })
            .catch((err) => {
                const ms = Date.now() - start;
                this._warmupPromise = null;
                this._warmupStatus = { state: 'failed', clients: this._clientsLabel, ms, error: err.message };
                console.warn(`[MediaResolver] Warmup finished with notice in ${ms}ms:`, err.message);
            });
        return this._warmupPromise;
    }

    async _resolveViaYtdlSecondary(cleanUrl, budgetMs = 8000) {
        if (budgetMs < 2500) return null;
        const ctrl = new AbortController();
        const timer = setTimeout(() => ctrl.abort(), budgetMs);
        try {
            for (const client of [Client.WebEmbedded, Client.Tv]) {
                const probeYtdl = new Ytdl({
                    clients: [client],
                    cookie: this._cookieValue || undefined,
                    fetch: this._createPatchedFetch(),
                    timeoutMs: budgetMs
                });
                try {
                    const info = await probeYtdl.getInfo(cleanUrl, { signal: ctrl.signal });
                    const playable = (info?.formats || []).filter(f => Boolean(f.url));
                    const sample = playable.find(f => f.hasVideo) || playable[0];
                    if (!sample) continue;
                    const range = await this._probeRangePlayable(sample.url);
                    if (range.ok) return info;
                } catch {}
            }
        } finally {
            clearTimeout(timer);
        }
        return null;
    }

    /**
     * Resolve YouTube info using Singleflight-coalesced ResilientCache (2m TTL + SWR),
     * fast IOS probe, primary cookie Ytdl pool, and Range-verified secondary fallback.
     */
    async _getYtdlInfo(cleanUrl, timeoutMs = 23000, { skipCache = false } = {}) {
        if (skipCache) {
            return this._fetchYtdlInfoUncached(cleanUrl, timeoutMs, { skipCache: true });
        }

        return this._infoCache.getOrLoad(
            `yt:${cleanUrl}`,
            () => this._fetchYtdlInfoUncached(cleanUrl, timeoutMs, { skipCache: false }),
            {
                ttlMs: INFO_CACHE_TTL_MS,
                staleTtlMs: INFO_CACHE_STALE_MS,
                skipCacheIf: (info) => !info || !(info.formats || []).some((f) => Boolean(f.url))
            }
        );
    }

    async _fetchYtdlInfoUncached(cleanUrl, timeoutMs = 23000, { skipCache = false } = {}) {
        const startedAt = Date.now();

        // Fast direct IOS probe first (resolves in ~0.4s with 206 streams when IP is accepted)
        if (Date.now() > this._iosCooldownUntil) {
            try {
                const iosInfo = await this._resolveViaIOS(cleanUrl);
                if (iosInfo) {
                    return iosInfo;
                }
            } catch (iosErr) {
                this._iosCooldownUntil = Date.now() + 5 * 60 * 1000;
                console.warn('[MediaResolver] Fast IOS probe unavailable (cooling down 5m):', iosErr.message);
            }
        }

        const effectiveTimeout = Math.max(Number(timeoutMs) || 23000, 23000);
        const controller = new AbortController();
        let timer = null;
        try {
            const info = await Promise.race([
                this.ytdl.getInfo(cleanUrl, { signal: controller.signal }),
                new Promise((_, reject) => {
                    timer = setTimeout(() => {
                        controller.abort();
                        reject(new Error(`Stream resolution timeout after ${effectiveTimeout}ms`));
                    }, effectiveTimeout);
                })
            ]);

            return info;
        } catch (err) {
            const elapsed = Date.now() - startedAt;
            const errLower = (err?.message || '').toLowerCase();
            if (!skipCache && elapsed < 12000 && !errLower.includes('incomplete youtube link')) {
                const secondaryInfo = await this._resolveViaYtdlSecondary(cleanUrl, Math.min(8000, 20000 - elapsed)).catch(() => null);
                if (secondaryInfo) {
                    return secondaryInfo;
                }
            }

            const attempts = Array.isArray(err?.attempts)
                ? err.attempts.map(a => `${a.client}${a.signedIn ? ':auth' : ''}=${a.code || a.reason || 'err'}`).join(', ')
                : '';
            let baseMsg = err?.message || 'YouTube stream resolution failed';
            if (baseMsg.startsWith('Stream resolution timeout')) {
                const done = this._recentSteps
                    .filter(s => s.t >= startedAt - 1000)
                    .slice(-8)
                    .map(s => s.label)
                    .join(', ');
                const pending = [...this._inFlightFetches.values()]
                    .map(p => `${p.tag}(${Date.now() - p.startedAt}ms)`)
                    .join(', ');
                const trace = [done ? `done: ${done}` : '', pending ? `pending: ${pending}` : '']
                    .filter(Boolean)
                    .join('; ');
                if (trace) baseMsg = `${baseMsg} [${trace}]`;
            }
            if (attempts && !baseMsg.includes(attempts)) {
                const detailSuffix = this._lastPlayerErrorDetail ? ` (${this._lastPlayerErrorDetail})` : '';
                const enriched = new Error(`${baseMsg} [${attempts}]${detailSuffix}`);
                enriched.attempts = err.attempts;
                throw enriched;
            }
            if (this._lastPlayerErrorDetail && !baseMsg.includes(this._lastPlayerErrorDetail)) {
                throw new Error(`${baseMsg} (${this._lastPlayerErrorDetail})`);
            }
            throw baseMsg !== err?.message ? new Error(baseMsg) : err;
        } finally {
            if (timer) clearTimeout(timer);
        }
    }

    /**
     * Normalizes all YouTube URL variations (shorts, youtu.be, embed, live) to canonical watch URL
     * and blocks non-HTTP(S) schemes or internal/reserved SSRF hostnames.
     */
    sanitizeUrl(url) {
        if (!url) return '';
        let str = '';
        if (typeof url === 'string') {
            str = url;
        } else if (typeof url === 'object' && url !== null) {
            str = url.url || url.targetUrl || '';
        } else {
            str = String(url);
        }
        const trimmed = str.trim();
        let parsed;
        try {
            parsed = new URL(trimmed);
        } catch {
            throw new Error('Please enter a valid http:// or https:// media URL.');
        }

        if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
            throw new Error('Only HTTP and HTTPS media URLs are permitted.');
        }
        if (parsed.username || parsed.password || isBlockedHostname(parsed.hostname)) {
            throw new Error('Private or internal network URLs are not permitted.');
        }

        const match = trimmed.match(/(?:youtu\.be\/|youtube\.com\/(?:embed\/|v\/|watch\?v=|watch\?.+&v=|shorts\/|live\/))([a-zA-Z0-9_-]+)/i);
        if (match && match[1]) {
            const vid = match[1];
            if (vid.length < 11) {
                throw new Error(`Incomplete YouTube link: ID "${vid}" has only ${vid.length} characters (must be 11). Please paste the complete video link.`);
            }
            return `https://www.youtube.com/watch?v=${vid.substring(0, 11)}`;
        }
        if (parsed.searchParams.has('v') && !trimmed.includes('/playlist')) {
            const vParam = parsed.searchParams.get('v');
            if (vParam && vParam.length < 11) {
                throw new Error(`Incomplete YouTube link: ID "${vParam}" has only ${vParam.length} characters (must be 11). Please paste the complete video link.`);
            }
            return `https://www.youtube.com/watch?v=${(vParam || '').substring(0, 11)}`;
        }
        return parsed.toString();
    }

    /**
     * Resolves complete metadata and available qualities for a YouTube or media URL
     */
    async resolveVideo(url) {
        if (!url) throw new Error('URL is required');

        const cleanUrl = this.sanitizeUrl(url);

        let info = null;
        let lastError = null;

        // Engine 1: Fast Ytdl with VisionOS-first priority & Mweb signed-in fallback
        try {
            info = await this._getYtdlInfo(cleanUrl, 23000);
        } catch (err1) {
            lastError = err1;
            const errStr = (err1?.message || '').toLowerCase();
            if (errStr.includes('incomplete youtube link')) {
                throw err1;
            }
            if (errStr.includes('unavailable') || errStr.includes('private') || errStr.includes('not found') || errStr.includes('404') || errStr.includes('does not exist')) {
                throw new Error("This video is unavailable or private on YouTube.");
            }
            console.warn('[MediaResolver] Ytdl client failed, falling back to oEmbed metadata:', err1.message);
        }

        // Engine 3: If all stream extractors failed, try oEmbed to at least extract metadata
        if (!info) {
            try {
                const oRes = await fetch(`https://www.youtube.com/oembed?url=${encodeURIComponent(cleanUrl)}&format=json`, {
                    signal: AbortSignal.timeout(4000)
                });
                if (oRes.ok) {
                    const oData = await oRes.json();
                    const ytMatch = cleanUrl.match(/(?:watch\?v=|shorts\/)([a-zA-Z0-9_-]{11})/);
                    const vid = ytMatch ? ytMatch[1] : '';
                    return {
                        id: vid,
                        url: cleanUrl,
                        title: oData.title || 'YouTube Video',
                        author: oData.author_name || 'YouTube Creator',
                        durationSeconds: 0,
                        formattedDuration: '00:00',
                        thumbnailUrl: oData.thumbnail_url || (vid ? `https://i.ytimg.com/vi/${vid}/hqdefault.jpg` : ''),
                        availableQualities: ['1080p', '720p', '480p', '360p', 'MP3'],
                        availableFormats: ['MP4', 'WebM', 'MP3', 'M4A'],
                        throttledCloud: true,
                        cloudError: lastError?.message || undefined,
                        bestAudioStream: null,
                        bestVideoStream: null,
                        allFormats: []
                    };
                }
            } catch (oErr) {
                console.warn('[MediaResolver] oEmbed fallback failed:', oErr.message);
            }

            const errStr = (lastError?.message || '').toLowerCase();
            if (errStr.includes('incomplete youtube link')) {
                throw lastError;
            }
            if (errStr.includes('not a youtube video url') || errStr.includes('not a youtube watch url')) {
                throw new Error("Invalid YouTube link format. Please copy the complete video URL from the YouTube app.");
            }
            if (errStr.includes('unavailable') || errStr.includes('private') || errStr.includes('not found') || errStr.includes('404')) {
                throw new Error("This video is unavailable, private, or deleted on YouTube.");
            }
            throw new Error(lastError?.message || "YouTube throttled cloud servers for this video. Please use the SaveZonix Extension or local companion for instant downloads.");
        }

        const details = info.videoDetails;
        const licenseMeta = this._extractLicenseMetadata(info);
        const formats = (info.formats || []).filter(f => Boolean(f.url));
        if (formats.length === 0) {
            return {
                id: details.videoId,
                url: details.video_url || cleanUrl,
                title: details.title || 'YouTube Video',
                author: details.author ? details.author.name : 'YouTube Creator',
                durationSeconds: parseInt(details.lengthSeconds || '0', 10),
                formattedDuration: this._formatDuration(parseInt(details.lengthSeconds || '0', 10)),
                thumbnailUrl: details.thumbnails && details.thumbnails.length > 0
                    ? details.thumbnails[details.thumbnails.length - 1].url
                    : `https://i.ytimg.com/vi/${details.videoId}/hqdefault.jpg`,
                availableQualities: ['1080p', '720p', '480p', '360p', 'MP3'],
                availableFormats: ['MP4', 'WebM', 'MP3', 'M4A'],
                throttledCloud: true,
                cloudError: 'Extractor returned formats without direct stream URLs',
                isCreativeCommons: licenseMeta.isCreativeCommons,
                license: licenseMeta.license,
                bestAudioStream: null,
                bestVideoStream: null,
                allFormats: []
            };
        }

        return this._buildResponsePayload({
            videoId: details.videoId,
            url: details.video_url || cleanUrl,
            title: details.title,
            author: details.author ? details.author.name : 'YouTube',
            durationSeconds: parseInt(details.lengthSeconds || '0', 10),
            thumbnailUrl: details.thumbnails && details.thumbnails.length > 0 
                ? details.thumbnails[details.thumbnails.length - 1].url 
                : `https://i.ytimg.com/vi/${details.videoId}/hqdefault.jpg`,
            isCreativeCommons: licenseMeta.isCreativeCommons,
            license: licenseMeta.license,
            formats
        });
    }

    _extractLicenseMetadata(info) {
        const rawLicense = String(
            info?.videoDetails?.license ||
            info?.player_response?.microformat?.playerMicroformatRenderer?.license ||
            info?.player_response?.videoDetails?.license ||
            ''
        ).trim();
        const isCreativeCommons = Boolean(
            info?.videoDetails?.isCreativeCommons === true ||
            /creative\s*commons/i.test(rawLicense) ||
            /\bcc[\s-]*by\b/i.test(rawLicense)
        );
        return {
            isCreativeCommons,
            license: rawLicense || (isCreativeCommons ? 'Creative Commons' : '')
        };
    }

    _buildResponsePayload({ videoId, url, title, author, durationSeconds, thumbnailUrl, isCreativeCommons = false, license = '', formats }) {
        const videoStreams = formats.filter(f => f.qualityLabel);
        const audioStreams = formats.filter(f => !f.qualityLabel && f.audioBitrate);

        const availableQualities = [];
        const qualityMap = new Map();

        const standardLabels = ['4K', '2160p', '1440p', '2K', '1080p', '720p', '480p', '360p'];
        for (const label of standardLabels) {
            const match = videoStreams.find(v => v.qualityLabel && v.qualityLabel.includes(label.replace('4K', '2160').replace('2K', '1440')));
            if (match && !qualityMap.has(label)) {
                qualityMap.set(label, match);
                availableQualities.push(label);
            }
        }
        if (!availableQualities.includes('MP3')) {
            availableQualities.push('MP3');
        }

        const bestAudio = this._safeChooseFormat(formats, { quality: 'highestaudio' }) || audioStreams[0] || formats.find(f => f.hasAudio) || formats[0];
        const bestVideo = this._safeChooseFormat(formats, { quality: 'highestvideo' }) || videoStreams[0] || formats.find(f => f.hasVideo) || formats[0];

        return {
            id: videoId,
            url,
            title,
            author,
            durationSeconds,
            formattedDuration: this._formatDuration(durationSeconds),
            thumbnailUrl,
            isCreativeCommons: Boolean(isCreativeCommons),
            license: String(license || ''),
            availableQualities,
            availableFormats: ['MP4', 'WebM', 'MP3', 'M4A'],
            bestAudioStream: bestAudio ? {
                url: bestAudio.url,
                mimeType: bestAudio.mimeType,
                bitrate: bestAudio.audioBitrate,
                sizeBytes: parseInt(bestAudio.contentLength || '0', 10)
            } : null,
            bestVideoStream: bestVideo ? {
                url: bestVideo.url,
                qualityLabel: bestVideo.qualityLabel,
                mimeType: bestVideo.mimeType,
                sizeBytes: parseInt(bestVideo.contentLength || '0', 10)
            } : null,
            allFormats: formats.map(f => ({
                itag: f.itag,
                qualityLabel: f.qualityLabel,
                audioBitrate: f.audioBitrate,
                mimeType: f.mimeType,
                contentLength: parseInt(f.contentLength || '0', 10),
                url: f.url
            }))
        };
    }

    /**
     * Resolves a specific requested quality format (e.g. "1080p", "720p", "MP3")
     */
    async resolveSpecificStream(url, quality = '1080p') {
        const cleanUrl = this.sanitizeUrl(url);
        let info = null;
        let lastErr = null;

        // Engine 1: Cached or live VisionOS + Mweb Ytdl pool
        try {
            info = await this._getYtdlInfo(cleanUrl, 23000);
        } catch (e1) {
            lastErr = e1;
            console.warn('[MediaResolver] Ytdl failed in resolveSpecificStream:', e1.message);
        }

        const playableFormats = (info?.formats || []).filter(f => Boolean(f.url));
        if (info && playableFormats.length > 0) {
            const formats = playableFormats;
            const title = info.videoDetails?.title || 'YouTube Video';
            const vidId = info.videoDetails?.videoId || '';
            const licenseMeta = this._extractLicenseMetadata(info);
            const thumbnailUrl = info.videoDetails?.thumbnails?.length
                ? info.videoDetails.thumbnails[info.videoDetails.thumbnails.length - 1].url
                : (vidId ? `https://i.ytimg.com/vi/${vidId}/hqdefault.jpg` : '');

            const pickBestAudio = () => {
                const audioWithBitrate = formats
                    .filter(f => f.url && f.hasAudio && !f.hasVideo)
                    .sort((a, b) => (Number(b.audioBitrate) || 0) - (Number(a.audioBitrate) || 0));
                return audioWithBitrate.find(f => f.mimeType?.includes('audio/mp4'))
                    || audioWithBitrate[0]
                    || this._safeChooseFormat(formats, { quality: 'highestaudio' })
                    || formats.find(f => f.url && f.hasAudio)
                    || formats[0];
            };

            if (quality.toUpperCase() === 'MP3' || quality.toUpperCase() === 'AUDIO') {
                const audio = pickBestAudio();
                return {
                    type: 'audio',
                    stream: audio,
                    title: info.videoDetails?.title || 'YouTube Audio',
                    thumbnailUrl,
                    isCreativeCommons: licenseMeta.isCreativeCommons,
                    license: licenseMeta.license,
                    sizeBytes: parseInt(audio?.contentLength || '0', 10)
                };
            }

            const rawQuality = String(quality || '').toLowerCase().trim();
            const qualityAliasMap = {
                '8k': '4320',
                '4k': '2160',
                '2k': '1440',
                'fhd': '1080',
                'hd': '720'
            };
            const targetLabel = (qualityAliasMap[rawQuality] || rawQuality).replace('p', '');
            const targetHeight = parseInt(targetLabel, 10) || 0;
            const parseFormatHeight = (label) => {
                const m = String(label || '').match(/(\d{3,4})p/i);
                return m ? parseInt(m[1], 10) : 0;
            };
            const matchesTargetQuality = (label) => {
                if (!label || !targetLabel) return false;
                if (targetHeight > 0) return parseFormatHeight(label) === targetHeight;
                return String(label).toLowerCase().trim().startsWith(targetLabel);
            };
            const byHeightAndBitrateDesc = (a, b) => {
                const hDiff = parseFormatHeight(b.qualityLabel) - parseFormatHeight(a.qualityLabel);
                if (hDiff !== 0) return hDiff;
                return (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0);
            };

            // Priority 1: Combined format (video+audio in one stream) matching requested quality
            const combinedFormat = formats
                .filter(f => matchesTargetQuality(f.qualityLabel) && f.hasAudio && f.hasVideo && f.url)
                .sort((a, b) => (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0))[0];

            if (combinedFormat) {
                return {
                    type: 'video',
                    videoStream: combinedFormat,
                    audioStream: null,
                    title,
                    thumbnailUrl,
                    isCreativeCommons: licenseMeta.isCreativeCommons,
                    license: licenseMeta.license,
                    sizeBytes: parseInt(combinedFormat.contentLength || '0', 10)
                };
            }

            // Priority 2: Separate video stream ordered by bitrate descending (2K/4K/8K prefer highest bitrate e.g. VP9 over lower-bitrate AV1)
            const matchingByQuality = formats
                .filter(f => matchesTargetQuality(f.qualityLabel) && f.url && f.hasVideo)
                .sort((a, b) => (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0));
            const fallbackVideo = formats
                .filter(f => f.url && f.hasVideo)
                .sort(byHeightAndBitrateDesc)[0];
            const video = (targetHeight >= 1440
                ? matchingByQuality[0]
                : (matchingByQuality.find(f => f.mimeType?.includes('video/mp4') && f.mimeType?.includes('avc1'))
                    || matchingByQuality.find(f => f.mimeType?.includes('video/mp4'))
                    || matchingByQuality[0]))
                       || fallbackVideo
                       || this._safeChooseFormat(formats, { quality: 'highestvideo' })
                       || formats[0];
            const audio = video?.hasAudio ? null : pickBestAudio();

            return {
                type: 'video',
                videoStream: video,
                audioStream: audio,
                title,
                thumbnailUrl,
                isCreativeCommons: licenseMeta.isCreativeCommons,
                license: licenseMeta.license,
                sizeBytes: (parseInt(video?.contentLength || '0', 10)) + (parseInt(audio?.contentLength || '0', 10))
            };
        }

        throw new Error(lastErr ? lastErr.message : 'Could not resolve playable stream from YouTube.');
    }

    _formatDuration(seconds) {
        if (!seconds || isNaN(seconds)) return '00:00';
        const h = Math.floor(seconds / 3600);
        const m = Math.floor((seconds % 3600) / 60);
        const s = Math.floor(seconds % 60);
        if (h > 0) {
            return `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
        }
        return `${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
    }
}

module.exports = new MediaResolver();
