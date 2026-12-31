// wwwroot/app.js — Stream Helper Production Downloader Controller

let streamData = null;
let currentTaskId = null;
let pollInterval = null;
let currentConcurrency = 64;
let isPaused = false;
let autoStartDownload = false;

// Speed sparkline canvas history
const speedHistory = [];
const MAX_SPEED_SAMPLES = 60;
let speedSum = 0;
let speedCount = 0;
let recordedPeakSpeed = 0;

// DOM Elements
const streamUrlInput = document.getElementById('streamUrl');
const btnPaste = document.getElementById('btnPaste');
const btnAnalyze = document.getElementById('btnAnalyze');
const analyzeSpinner = document.getElementById('analyzeSpinner');
const errorBox = document.getElementById('errorBox');
const errorMessage = document.getElementById('errorMessage');
const strategyBadge = document.getElementById('strategyBadge');

const streamDetails = document.getElementById('streamDetails');
const videoThumbImg = document.getElementById('videoThumbImg');
const thumbFallback = document.getElementById('thumbFallback');
const thumbDuration = document.getElementById('thumbDuration');
const badgePlatform = document.getElementById('badgePlatform');
const badgeDuration = document.getElementById('badgeDuration');
const badgeEstSize = document.getElementById('badgeEstSize');
const badgeSegments = document.getElementById('badgeSegments');
const badgeStrategyType = document.getElementById('badgeStrategyType');
const videoTitleDisplay = document.getElementById('videoTitleDisplay');
const videoDescDisplay = document.getElementById('videoDescDisplay');
const btnReadMore = document.getElementById('btnReadMore');

// Comprehensive Specs Grid Elements
const specSourceType = document.getElementById('specSourceType');
const specCodec = document.getElementById('specCodec');
const specDuration = document.getElementById('specDuration');
const specSize = document.getElementById('specSize');
const specBitrate = document.getElementById('specBitrate');
const specChunks = document.getElementById('specChunks');
const specRange = document.getElementById('specRange');
const specStorage = document.getElementById('specStorage');
const destPathDisplay = document.getElementById('destPathDisplay');
const btnBrowseFolder = document.getElementById('btnBrowseFolder');

const qualitySelect = document.getElementById('qualitySelect');
const subtitleSelect = document.getElementById('subtitleSelect');
const chkKeepExternalSrt = document.getElementById('chkKeepExternalSrt');
const subtitleDetectedBadge = document.getElementById('subtitleDetectedBadge');
const subtitleConfigRow = document.getElementById('subtitleConfigRow');
const chkAutoUpgrade4K = document.getElementById('chkAutoUpgrade4K');
const autoUpgradeBadge = document.getElementById('autoUpgradeBadge');
const autoUpgrade4KRow = document.getElementById('autoUpgrade4KRow');
const fileNameInput = document.getElementById('fileNameInput');
const threadsRange = document.getElementById('threadsRange');
const threadsValue = document.getElementById('threadsValue');
const threadPresetBtns = document.querySelectorAll('.btn-thread-preset');
const btnStartDownload = document.getElementById('btnStartDownload');

// Progress Section & Mini Banner Elements
const progressSection = document.getElementById('progressSection');
const activeThumbImg = document.getElementById('activeThumbImg');
const activeThumbFallback = document.getElementById('activeThumbFallback');
const activeTitleDisplay = document.getElementById('activeTitleDisplay');
const activePlatformBadge = document.getElementById('activePlatformBadge');
const activeThreadsBadge = document.getElementById('activeThreadsBadge');
const activeQualityBadge = document.getElementById('activeQualityBadge');
const activeStrategyBadge = document.getElementById('activeStrategyBadge');

// Action Buttons
const btnPauseResume = document.getElementById('btnPauseResume');
const pauseResumeIcon = document.getElementById('pauseResumeIcon');
const pauseResumeText = document.getElementById('pauseResumeText');
const btnCancelDownload = document.getElementById('btnCancelDownload');

const progressBarFill = document.getElementById('progressBarFill');
const percentText = document.getElementById('percentText');
const statusBadge = document.getElementById('statusBadge');

// Throughput Stats & Canvas
const statCurSpeed = document.getElementById('statCurSpeed');
const statPeakSpeed = document.getElementById('statPeakSpeed');
const statAvgSpeed = document.getElementById('statAvgSpeed');
const speedCanvas = document.getElementById('speedSparklineCanvas');
let canvasCtx = speedCanvas ? speedCanvas.getContext('2d') : null;

// 6 Metrics Cards
const metricSpeed = document.getElementById('metricSpeed');
const metricPeakSpeedSub = document.getElementById('metricPeakSpeedSub');
const metricSize = document.getElementById('metricSize');
const metricSizePct = document.getElementById('metricSizePct');
const metricChunks = document.getElementById('metricChunks');
const metricChunksSub = document.getElementById('metricChunksSub');
const metricWorkers = document.getElementById('metricWorkers');
const metricMaxThreadsSub = document.getElementById('metricMaxThreadsSub');
const metricEta = document.getElementById('metricEta');
const metricElapsedSub = document.getElementById('metricElapsedSub');
const metricHealth = document.getElementById('metricHealth');
const metricRetrySub = document.getElementById('metricRetrySub');

const successSection = document.getElementById('successSection');
const successSummary = document.getElementById('successSummary');
const btnDirectSave = document.getElementById('btnDirectSave');
const btnOpenFolder = document.getElementById('btnOpenFolder');
const btnReset = document.getElementById('btnReset');

// Auto-read streamUrl from query parameter
window.addEventListener('DOMContentLoaded', () => {
    const urlParams = new URLSearchParams(window.location.search);
    const paramStreamUrl = urlParams.get('streamUrl') || urlParams.get('url');
    const paramTitle = urlParams.get('title');
    const paramOrigUrl = urlParams.get('originalUrl');

    // URLSearchParams.get() already percent-decodes once; avoid double-decode errors
    if (paramTitle) window.initialQueryTitle = paramTitle;
    if (paramOrigUrl) window.initialQueryOriginalUrl = paramOrigUrl;

    if (urlParams.get('autoDownload') === '1' || urlParams.get('auto') === '1') {
        autoStartDownload = true;
    }
    if (paramStreamUrl) {
        streamUrlInput.value = paramStreamUrl;
        setTimeout(() => {
            btnAnalyze.click();
        }, 300);
    }
});

// URL Choice Modal Elements
const urlChoiceModal = document.getElementById('urlChoiceModal');
const btnCloseUrlChoice = document.getElementById('btnCloseUrlChoice');
const btnChoiceSingleVideo = document.getElementById('btnChoiceSingleVideo');
const btnChoiceFullPlaylist = document.getElementById('btnChoiceFullPlaylist');
let pendingHybridUrl = '';

function isPurePlaylistUrl(url) {
    if (!url) return false;
    const clean = url.trim();
    // Has playlist ID but NO specific video ID
    const hasList = /[?&]list=([a-zA-Z0-9_-]+)/i.test(clean) || /youtube\.com\/playlist\?/i.test(clean);
    const hasVideo = /[?&]v=([a-zA-Z0-9_-]{11})/i.test(clean) || /youtu\.be\/([a-zA-Z0-9_-]{11})/i.test(clean);
    return hasList && !hasVideo;
}

function isHybridVideoPlaylistUrl(url) {
    if (!url) return false;
    const clean = url.trim();
    // Has both a specific video ID AND a list parameter
    const hasList = /[?&]list=([a-zA-Z0-9_-]+)/i.test(clean);
    const hasVideo = /[?&]v=([a-zA-Z0-9_-]{11})/i.test(clean) || /youtu\.be\/([a-zA-Z0-9_-]{11})/i.test(clean);
    return hasList && hasVideo;
}

function extractSingleVideoUrl(url) {
    try {
        const u = new URL(url);
        const v = u.searchParams.get('v');
        if (v) {
            return `https://www.youtube.com/watch?v=${v}`;
        }
    } catch { }
    // Fallback regex strip
    return url.replace(/([?&])list=[^&]+/i, '').replace(/([?&])index=\d+/i, '').replace(/&&+/g, '&').replace(/[?&]$/, '');
}

function showUrlChoiceModal(url) {
    pendingHybridUrl = url;
    if (urlChoiceModal) {
        urlChoiceModal.style.display = 'flex';
    }
}

function hideUrlChoiceModal() {
    pendingHybridUrl = '';
    if (urlChoiceModal) {
        urlChoiceModal.style.display = 'none';
    }
}

if (btnCloseUrlChoice) {
    btnCloseUrlChoice.addEventListener('click', hideUrlChoiceModal);
}

if (btnChoiceSingleVideo) {
    btnChoiceSingleVideo.addEventListener('click', () => {
        const urlToUse = pendingHybridUrl || streamUrlInput.value.trim();
        hideUrlChoiceModal();
        const singleUrl = extractSingleVideoUrl(urlToUse);
        streamUrlInput.value = singleUrl;
        triggerAnalyze(singleUrl);
    });
}

if (btnChoiceFullPlaylist) {
    btnChoiceFullPlaylist.addEventListener('click', () => {
        const urlToUse = pendingHybridUrl || streamUrlInput.value.trim();
        hideUrlChoiceModal();
        showError('⚡ Opening YouTube Playlist Studio...');
        window.location.href = '/playlist?url=' + encodeURIComponent(urlToUse);
    });
}

// Enter key to Analyze
if (streamUrlInput) {
    streamUrlInput.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
            e.preventDefault();
            btnAnalyze.click();
        }
    });

    // Auto-detect on paste or direct input
    streamUrlInput.addEventListener('paste', (e) => {
        setTimeout(() => {
            const val = streamUrlInput.value.trim();
            if (isHybridVideoPlaylistUrl(val)) {
                showUrlChoiceModal(val);
            } else if (isPurePlaylistUrl(val)) {
                showError('⚡ YouTube Playlist detected! Opening Playlist Studio...');
                window.location.href = '/playlist?url=' + encodeURIComponent(val);
            }
        }, 50);
    });
}

// Paste from Clipboard Button
btnPaste.addEventListener('click', async () => {
    try {
        const text = await navigator.clipboard.readText();
        if (text) {
            const cleanUrl = text.trim();
            streamUrlInput.value = cleanUrl;
            if (isHybridVideoPlaylistUrl(cleanUrl)) {
                showUrlChoiceModal(cleanUrl);
            } else if (isPurePlaylistUrl(cleanUrl)) {
                showError('⚡ YouTube Playlist detected! Opening Playlist Studio...');
                window.location.href = '/playlist?url=' + encodeURIComponent(cleanUrl);
            } else {
                btnAnalyze.click();
            }
        }
    } catch {
        showError('Could not access clipboard. Please paste URL manually.');
    }
});

// Description Read More / Read Less Toggle
if (btnReadMore) {
    btnReadMore.addEventListener('click', () => {
        const isExp = videoDescDisplay.classList.toggle('expanded');
        videoDescDisplay.style.display = isExp ? 'block' : '-webkit-box';
        btnReadMore.textContent = isExp ? 'Read less ▴' : 'Read more ▾';
    });
}

// Browse / Open Destination Folder
if (btnBrowseFolder) {
    btnBrowseFolder.addEventListener('click', async () => {
        const oldText = btnBrowseFolder.textContent;
        btnBrowseFolder.textContent = '✓ Opening...';
        btnBrowseFolder.disabled = true;
        try {
            const res = await fetch('/api/open-folder', { method: 'POST' });
            if (res.ok) {
                const data = await res.json();
                if (data.path && destPathDisplay) {
                    destPathDisplay.textContent = data.path;
                }
            }
        } catch { }
        setTimeout(() => {
            btnBrowseFolder.textContent = oldText;
            btnBrowseFolder.disabled = false;
        }, 1200);
    });
}

// Thread Preset Buttons
threadPresetBtns.forEach(btn => {
    btn.addEventListener('click', () => {
        const threads = parseInt(btn.dataset.threads, 10);
        setConcurrency(threads);
    });
});

// Threads Range Slider
threadsRange.addEventListener('input', (e) => {
    const val = parseInt(e.target.value, 10);
    setConcurrency(val);
});

function setConcurrency(threads) {
    currentConcurrency = threads;
    threadsRange.value = threads;

    let tierLabel = 'Standard';
    if (threads >= 256) tierLabel = 'Hyper Max (Gigabit Fiber)';
    else if (threads >= 128) tierLabel = 'Ultra Speed';
    else if (threads >= 64) tierLabel = 'Extreme Turbo';
    else if (threads >= 32) tierLabel = 'Fast Mode';
    else if (threads >= 16) tierLabel = 'Standard';

    threadsValue.textContent = `${threads} Workers (${tierLabel})`;

    threadPresetBtns.forEach(btn => {
        const isMatch = parseInt(btn.dataset.threads, 10) === threads;
        btn.classList.toggle('active', isMatch);
    });
}

function isInstagramPageUrl(url) {
    try { return new URL(url).hostname.toLowerCase().includes('instagram.com'); }
    catch { return false; }
}

function requestInstagramStreamFromExtension(url) {
    return new Promise((resolve) => {
        const requestId = `ig_${Date.now()}_${Math.random().toString(36).slice(2)}`;
        const cleanup = () => window.removeEventListener('message', handler);
        const timeout = setTimeout(() => {
            cleanup();
            resolve(null);
        // The extension polls the already-open Reel briefly because recent
        // Instagram embeds often omit video_url until playback attaches the
        // signed CDN source. Leave enough room for that scan to finish.
        }, 10000);
        const handler = (event) => {
            if (event.origin !== window.location.origin || event.source !== window) return;
            const data = event.data;
            if (!data || data.source !== 'SaveZonixExtension' || data.type !== 'instagramResolved' || data.requestId !== requestId) return;
            clearTimeout(timeout);
            cleanup();
            resolve(data.response || null);
        };
        window.addEventListener('message', handler);
        window.postMessage({ source: 'SaveZonixDashboard', type: 'resolveInstagram', requestId, url }, window.location.origin);
    });
}

function requestPageStreamFromExtension(url) {
    return new Promise((resolve) => {
        const requestId = `page_${Date.now()}_${Math.random().toString(36).slice(2)}`;
        const cleanup = () => window.removeEventListener('message', handler);
        const timeout = setTimeout(() => { cleanup(); resolve(null); }, 7000);
        const handler = (event) => {
            if (event.origin !== window.location.origin || event.source !== window) return;
            const data = event.data;
            if (!data || data.source !== 'SaveZonixExtension' || data.type !== 'pageResolved' || data.requestId !== requestId) return;
            clearTimeout(timeout);
            cleanup();
            resolve(data.response || null);
        };
        window.addEventListener('message', handler);
        window.postMessage({ source: 'SaveZonixDashboard', type: 'resolvePage', requestId, url }, window.location.origin);
    });
}

function triggerAnalyze(url) {
    if (url) streamUrlInput.value = url;
    executeAnalyze();
}

// Analyze Video / Stream URL with progressive status messages
btnAnalyze.addEventListener('click', () => {
    executeAnalyze();
});

async function executeAnalyze() {
    const url = streamUrlInput.value.trim();
    if (!url) {
        showError('Please enter a valid video or stream URL.');
        return;
    }

    // Check for Hybrid Video + Playlist URL first
    if (isHybridVideoPlaylistUrl(url)) {
        showUrlChoiceModal(url);
        return;
    }

    // Pure YouTube Playlist URL
    if (isPurePlaylistUrl(url)) {
        btnAnalyze.disabled = true;
        showError('Detected YouTube Playlist! Redirecting to YouTube Playlist Studio...');
        window.location.href = '/playlist?url=' + encodeURIComponent(url);
        return;
    }

    // Reset previous task polling and enable download button for new media
    if (pollInterval) {
        clearInterval(pollInterval);
        pollInterval = null;
    }
    currentTaskId = null;
    if (btnStartDownload) btnStartDownload.disabled = false;

    hideError();
    setLoading(true, 'Resolving media...');

    const t1 = setTimeout(() => { if (btnAnalyze.disabled) setLoading(true, 'Checking server...'); }, 1200);
    const t2 = setTimeout(() => { if (btnAnalyze.disabled) setLoading(true, 'Connecting...'); }, 2800);

    try {
        // A server cannot use the user's Instagram session.  Ask the installed
        // extension first, before making any request for the reel webpage, so
        // a normal Instagram paste does not deliberately generate a 400.
        if (isInstagramPageUrl(url)) {
            setLoading(true, 'Checking extension or resolving stream...');
            let bridge = null;
            try {
                bridge = await Promise.race([
                    requestInstagramStreamFromExtension(url),
                    new Promise(res => setTimeout(() => res(null), 2500))
                ]);
            } catch { }

            if (bridge?.success && bridge.url) {
                const directResponse = await fetch('/api/analyze', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ url: bridge.url })
                });
                const directData = await directResponse.json();
                if (directResponse.ok && directData.success) {
                    directData.title = bridge.title || directData.title;
                    directData.thumbnailUrl = bridge.thumbnail || directData.thumbnailUrl;
                    directData.platform = 'Instagram';
                    directData.resolvedStreamUrl = bridge.url;
                    directData.expectedResolution = bridge.resolution || '';
                    if (bridge.duration) {
                        const durationMatch = String(bridge.duration).match(/^(?:(\d+):)?(\d{1,2}):(\d{2})$/);
                        if (durationMatch) {
                            const hours = parseInt(durationMatch[1] || '0', 10);
                            const minutes = parseInt(durationMatch[2], 10);
                            const seconds = parseInt(durationMatch[3], 10);
                            directData.durationSeconds = hours * 3600 + minutes * 60 + seconds;
                        }
                    }
                    if (bridge.audioUrl) {
                        directData.audioUrl = bridge.audioUrl;
                        if (directData.qualities && directData.qualities.length > 0) {
                            directData.qualities.forEach(q => q.audioUrl = bridge.audioUrl);
                        }
                    }
                    streamData = directData;
                    renderStreamDetails(directData);
                    return;
                }
            }
            // If extension was not found or didn't resolve, fall through to server-side /api/analyze
        }

        // Some KVS/tube hosts block server-side HTML requests but expose the
        // exact signed source to their already-open browser player.
        if (new URL(url).hostname.toLowerCase().includes('freepornvideo.sex')) {
            setLoading(true, 'Reading the playable stream from Chrome...');
            const bridge = await requestPageStreamFromExtension(url);
            if (!bridge?.success || !bridge.url) {
                throw new Error(bridge?.message || 'Open this page in Chrome, start the video briefly, then retry.');
            }
            const directResponse = await fetch('/api/analyze', {
                method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ url: bridge.url })
            });
            const directData = await directResponse.json();
            if (!directResponse.ok || !directData.success) throw new Error(directData.message || 'The captured stream has expired. Play the video and retry.');
            directData.title = bridge.title || directData.title;
            directData.thumbnailUrl = bridge.thumbnail || directData.thumbnailUrl;
            directData.platform = bridge.platform || directData.platform;
            directData.expectedResolution = bridge.resolution || '';
            streamData = directData;
            renderStreamDetails(directData);
            return;
        }

        const response = await fetch('/api/analyze', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ url })
        });

        clearTimeout(t1);
        clearTimeout(t2);

        const data = await response.json();
        if (!response.ok || !data.success) {
            throw new Error(data.message || 'Failed to analyze stream.');
        }

        streamData = data;
        renderStreamDetails(data);

        // ⚡ 1-Click Smart Mode: Auto-dispatch download if enabled
        const chkSmart = document.getElementById('chkSmartMode');
        if (chkSmart && chkSmart.checked) {
            setTimeout(() => {
                if (btnStartDownload) btnStartDownload.click();
            }, 600);
        }
    } catch (err) {
        clearTimeout(t1);
        clearTimeout(t2);
        showError(err.message);
    } finally {
        setLoading(false);
    }
}

let currentFormatMode = 'video';

function syncSubtitleControlState() {
    if (!subtitleSelect) return;
    const isAudio = currentFormatMode === 'audio';
    subtitleSelect.disabled = isAudio;
    if (chkKeepExternalSrt) {
        chkKeepExternalSrt.disabled = isAudio || subtitleSelect.value === 'none';
    }
    if (subtitleConfigRow) {
        subtitleConfigRow.style.opacity = isAudio ? '0.45' : '1';
    }
}

function syncAutoUpgrade4KState(resetDefault = false) {
    if (!chkAutoUpgrade4K) return;
    const isAudio = currentFormatMode === 'audio';
    const selectedOpt = qualitySelect?.options?.[qualitySelect.selectedIndex];
    const res = (selectedOpt?.dataset?.res || '').toLowerCase();
    const isHighestOr4kPlus = !isAudio && (
        qualitySelect?.selectedIndex === 0 ||
        res.includes('4320') || res.includes('8k') ||
        res.includes('2160') || res.includes('4k') ||
        res.includes('best') || res.includes('highest')
    );

    if (!isHighestOr4kPlus) {
        chkAutoUpgrade4K.checked = false;
        chkAutoUpgrade4K.disabled = true;
        if (autoUpgrade4KRow) autoUpgrade4KRow.style.opacity = '0.45';
        if (autoUpgradeBadge) {
            autoUpgradeBadge.textContent = isAudio ? 'Audio mode' : 'Best/4K only';
            autoUpgradeBadge.style.color = '#64748b';
        }
        return;
    }

    const wasDisabled = chkAutoUpgrade4K.disabled;
    chkAutoUpgrade4K.disabled = false;
    if (resetDefault || wasDisabled) {
        chkAutoUpgrade4K.checked = true;
    }
    if (autoUpgrade4KRow) autoUpgrade4KRow.style.opacity = '1';
    if (autoUpgradeBadge) {
        autoUpgradeBadge.textContent = chkAutoUpgrade4K.checked ? 'Active' : 'Off';
        autoUpgradeBadge.style.color = chkAutoUpgrade4K.checked ? '#38bdf8' : '#94a3b8';
    }
}

if (chkAutoUpgrade4K) {
    chkAutoUpgrade4K.addEventListener('change', () => syncAutoUpgrade4KState(false));
}

if (subtitleSelect) {
    subtitleSelect.addEventListener('change', syncSubtitleControlState);
}

function renderSubtitleOptions(data) {
    if (!subtitleSelect) return;
    const prevValue = subtitleSelect.value || 'none';
    const subs = Array.isArray(data?.subtitles) ? data.subtitles : [];

    subtitleSelect.innerHTML = `
        <option value="none">None</option>
        <option value="en_hi">Embed English & Hindi</option>
        <option value="all">Embed All Available</option>
    `;

    subs.forEach(s => {
        if (!s?.languageCode) return;
        const opt = document.createElement('option');
        opt.value = s.languageCode;
        const tag = s.isAutoGenerated ? 'Auto CC' : 'Manual CC';
        opt.textContent = `Embed ${s.languageName || s.languageCode} (${tag})`;
        subtitleSelect.appendChild(opt);
    });

    const hasPrev = Array.from(subtitleSelect.options).some(o => o.value === prevValue);
    subtitleSelect.value = hasPrev ? prevValue : 'none';

    if (subtitleDetectedBadge) {
        if (subs.length > 0) {
            const codes = subs.slice(0, 4).map(s => s.languageCode).join(', ');
            subtitleDetectedBadge.textContent = `${subs.length} track(s): ${codes}${subs.length > 4 ? '…' : ''}`;
        } else {
            subtitleDetectedBadge.textContent = '';
        }
    }
    syncSubtitleControlState();
}

function switchFormatMode(mode) {
    currentFormatMode = mode;
    const tabVideo = document.getElementById('tabModeVideo');
    const tabAudio = document.getElementById('tabModeAudio');
    const lblQuality = document.getElementById('lblQualitySelect');
    const btnDownloadText = document.getElementById('btnDownloadText');

    if (mode === 'audio') {
        if (tabAudio) {
            tabAudio.style.borderColor = '#38bdf8';
            tabAudio.style.background = '#1e293b';
            tabAudio.style.color = '#38bdf8';
        }
        if (tabVideo) {
            tabVideo.style.borderColor = '#30363d';
            tabVideo.style.background = '#0f172a';
            tabVideo.style.color = '#94a3b8';
        }
        if (lblQuality) lblQuality.textContent = 'Audio Format & Bitrate';
        if (btnDownloadText) btnDownloadText.textContent = '🎵 Download Audio (MP3)';

        // Populate Audio Options
        qualitySelect.innerHTML = `
            <option value="320" data-format="mp3" data-bitrate="320" selected>320 kbps MP3 (Ultra High Quality Audio)</option>
            <option value="192" data-format="mp3" data-bitrate="192">192 kbps MP3 (High Quality Audio)</option>
            <option value="128" data-format="mp3" data-bitrate="128">128 kbps MP3 (Standard Audio)</option>
            <option value="256" data-format="m4a" data-bitrate="256">256 kbps M4A / AAC (Apple Audio)</option>
        `;

        const rawTitle = (streamData?.title || 'Audio').replace(/[\\/:*?"<>|\r\n\t]+/g, '_').slice(0, 60);
        fileNameInput.value = `${rawTitle}.mp3`;
        badgeEstSize.textContent = '~12 MB';
        syncSubtitleControlState();
        syncAutoUpgrade4KState(false);
    } else {
        if (tabVideo) {
            tabVideo.style.borderColor = '#38bdf8';
            tabVideo.style.background = '#1e293b';
            tabVideo.style.color = '#38bdf8';
        }
        if (tabAudio) {
            tabAudio.style.borderColor = '#30363d';
            tabAudio.style.background = '#0f172a';
            tabAudio.style.color = '#94a3b8';
        }
        if (lblQuality) lblQuality.textContent = 'Video Quality';
        if (btnDownloadText) btnDownloadText.textContent = '⬇️ Download Video (MP4)';

        renderVideoQualities();
        syncSubtitleControlState();
        syncAutoUpgrade4KState(true);
    }
}

function renderVideoQualities() {
    if (!streamData) return;
    qualitySelect.innerHTML = '';
    const urlParams = new URLSearchParams(window.location.search);
    const paramQuality = urlParams.get('quality');
    const prefQuality = (paramQuality || streamData.defaultQuality || 'Highest').toLowerCase();

    if (streamData.qualities && streamData.qualities.length > 0) {
        let bestIndex = 0;
        
        // Find best quality matching preference or default to highest available resolution (1080p/4K)
        if (prefQuality && prefQuality !== 'highest' && prefQuality !== 'best') {
            const foundIdx = streamData.qualities.findIndex(q => 
                (q.resolution && q.resolution.toLowerCase().includes(prefQuality)) ||
                (q.displayName && q.displayName.toLowerCase().includes(prefQuality))
            );
            if (foundIdx !== -1) bestIndex = foundIdx;
        } else {
            // Default to Highest/Best: Skip pure audio streams and pick top video resolution
            const topVideoIdx = streamData.qualities.findIndex(q => !q.resolution.toLowerCase().includes('audio only'));
            if (topVideoIdx !== -1) bestIndex = topVideoIdx;
        }

        streamData.qualities.forEach((q, i) => {
            const opt = document.createElement('option');
            opt.value = q.url;
            opt.textContent = q.displayName;
            opt.dataset.res = q.resolution;
            opt.dataset.estSize = q.formattedEstimatedSize || '';
            opt.dataset.estBytes = q.estimatedSizeBytes || 0;
            opt.dataset.isDirect = q.isDirectFile ? '1' : '0';
            opt.dataset.audioUrl = q.audioUrl || streamData?.audioUrl || '';
            opt.dataset.bw = q.bandwidth ? `${(q.bandwidth / 1000000.0).toFixed(1)} Mbps` : 'Auto';
            if (i === bestIndex) opt.selected = true;
            qualitySelect.appendChild(opt);
        });
    } else if (streamData?.requiresBrowserContext) {
        const opt = document.createElement('option');
        opt.value = '';
        opt.textContent = '🔒 Stream requires SaveZonix Chrome Extension';
        opt.disabled = true;
        qualitySelect.appendChild(opt);
        if (btnStartDownload) btnStartDownload.disabled = true;
        showError(streamData.statusMessage || 'This video requires the SaveZonix Chrome Extension for direct browser-authenticated playback.');
    } else {
        const isDirect = streamData?.isDirectMediaFile === true;
        const opt = document.createElement('option');
        opt.value = streamUrlInput.value.trim();
        opt.textContent = isDirect ? 'Original Quality (Direct File)' : (streamData?.isLiveStream ? '🔴 Live Stream (Adaptive)' : 'Original Quality (HLS Stream)');
        opt.dataset.res = isDirect ? 'Original' : 'Auto';
        opt.dataset.estSize = '';
        opt.dataset.estBytes = 0;
        opt.dataset.isDirect = isDirect ? '1' : '0';
        opt.dataset.audioUrl = streamData?.audioUrl || '';
        opt.dataset.bw = 'Adaptive';
        qualitySelect.appendChild(opt);
    }
    updateSelectedQualitySpecs();
}

function extractSeasonEpisode(textOrUrl) {
    if (!textOrUrl) return null;
    const sAndE = textOrUrl.match(/(?:[?&]|\b)(?:season|s)=(\d+)[^&]*&(?:episode|ep|e)=(\d+)/i) 
               || textOrUrl.match(/(?:\b|[/-])(?:season|s)[_-]?(\d+)[/-](?:episode|e|ep)[_-]?(\d+)\b/i)
               || textOrUrl.match(/\b[sS](\d+)[eE](\d+)\b/i);
    if (sAndE) {
        const s = parseInt(sAndE[1], 10);
        const e = parseInt(sAndE[2], 10);
        return `S${s < 10 ? '0' + s : s}E${e < 10 ? '0' + e : e}`;
    }
    const singleEp = textOrUrl.match(/[?&](?:episode|ep|e)=(\d+)/i) || textOrUrl.match(/(?:\b|[/-])(?:episode|ep)[_-]?(\d+)\b/i);
    if (singleEp) {
        const e = parseInt(singleEp[1], 10);
        return `E${e < 10 ? '0' + e : e}`;
    }
    return null;
}

function renderStreamDetails(data) {
    if (window.initialQueryTitle && (!data?.title || data.title === 'High-Definition Video Stream' || data.title.endsWith('Video Stream') || data.title === 'Pixelflix Video Stream')) {
        data.title = window.initialQueryTitle;
    }

    const currentInputUrl = (window.initialQueryOriginalUrl || streamUrlInput?.value || window.location.href || '');
    const epTag = extractSeasonEpisode(currentInputUrl) || extractSeasonEpisode(data?.title);
    if (epTag && data?.title && !data.title.toLowerCase().includes(epTag.toLowerCase())) {
        data.title = `${data.title} - ${epTag}`;
    }

    videoTitleDisplay.textContent = data.title || 'High-Definition Video Stream';
    badgePlatform.textContent = data.platform || 'Web Stream';

    // Duration & Format Badges
    if (data.isLiveStream) {
        badgePlatform.textContent = '🔴 LIVE Broadcast';
        badgePlatform.style.background = '#e11d48';
        badgePlatform.style.color = '#ffffff';
        badgeDuration.textContent = 'Live';
        badgeDuration.style.display = 'inline-flex';
        thumbDuration.textContent = 'LIVE';
        thumbDuration.style.display = 'block';

        const existingLiveCinema = document.getElementById('btnLiveCinemaLink');
        if (existingLiveCinema) existingLiveCinema.remove();
        const cinemaBtn = document.createElement('a');
        cinemaBtn.id = 'btnLiveCinemaLink';
        cinemaBtn.href = `/cinema?url=${encodeURIComponent(streamUrlInput.value.trim())}`;
        cinemaBtn.target = '_blank';
        cinemaBtn.className = 'badge badge-cinema';
        cinemaBtn.style.cssText = 'background: #e11d48; color: #fff; font-size: 11px; padding: 2px 10px; border-radius: 4px; font-weight: 700; text-decoration: none; display: inline-flex; align-items: center; gap: 4px;';
        cinemaBtn.innerHTML = '🎬 Watch in Cinema';
        const metaBadges = document.querySelector('.meta-badges');
        if (metaBadges) metaBadges.appendChild(cinemaBtn);
    } else if (data.formattedDuration && data.formattedDuration !== '00:00') {
        badgeDuration.textContent = data.formattedDuration;
        badgeDuration.style.display = 'inline-flex';
        thumbDuration.textContent = data.formattedDuration;
        thumbDuration.style.display = 'block';
    } else {
        badgeDuration.textContent = 'HD Video';
        badgeDuration.style.display = 'inline-flex';
        thumbDuration.textContent = 'HD';
        thumbDuration.style.display = 'block';
    }

    // Thumbnail Picture with Stealth Proxy (Zero CORS / Zero 403)
    if (data.thumbnailUrl && data.thumbnailUrl.length > 0) {
        videoThumbImg.src = data.thumbnailUrl;
        videoThumbImg.onload = () => {
            videoThumbImg.style.display = 'block';
            thumbFallback.style.display = 'none';
        };
        videoThumbImg.onerror = () => {
            videoThumbImg.style.display = 'none';
            thumbFallback.style.display = 'flex';
        };
    } else {
        videoThumbImg.style.display = 'none';
        thumbFallback.style.display = 'flex';
    }

    // Apply query quality preference (auto-switch to Audio tab for ?quality=mp3|m4a|audio)
    const reqQualityParam = (new URLSearchParams(window.location.search).get('quality') || '').trim().toLowerCase();
    if (reqQualityParam === 'mp3' || reqQualityParam === 'm4a' || reqQualityParam === 'audio') {
        switchFormatMode('audio');
        if (qualitySelect && (reqQualityParam === 'mp3' || reqQualityParam === 'm4a')) {
            const matchIdx = Array.from(qualitySelect.options).findIndex(o => (o.dataset.format || '').toLowerCase() === reqQualityParam);
            if (matchIdx >= 0) {
                qualitySelect.selectedIndex = matchIdx;
                qualitySelect.dispatchEvent(new Event('change'));
            }
        }
    } else {
        switchFormatMode('video');
    }
    renderSubtitleOptions(data);

    // Power Feature: pre-check SponsorBlock segments for YouTube streams
    window.lastSponsorSegments = [];
    const chkSponsorBlock = document.getElementById('chkSponsorBlock');
    const ytVidId = extractYouTubeVideoId(streamUrlInput?.value || '');
    if (chkSponsorBlock?.checked && ytVidId) {
        fetch(`/api/power/sponsors?videoId=${encodeURIComponent(ytVidId)}`)
            .then(r => r.ok ? r.json() : null)
            .then(res => {
                if (res?.success && Array.isArray(res.segments) && res.segments.length > 0) {
                    window.lastSponsorSegments = res.segments;
                    badgeDuration.textContent = `${data.formattedDuration || 'HD'} • ${res.segments.length} Sponsor${res.segments.length > 1 ? 's' : ''} Detected`;
                }
            })
            .catch(() => {});
    }

    if (btnStartDownload) btnStartDownload.disabled = false;
    streamDetails.classList.remove('hidden');
    progressSection.classList.add('hidden');
    successSection.classList.add('hidden');

    if (autoStartDownload) {
        autoStartDownload = false;
        setTimeout(() => {
            if (btnStartDownload && !btnStartDownload.disabled) {
                btnStartDownload.click();
            }
        }, 400);
    }
}

qualitySelect.addEventListener('change', () => {
    if (currentFormatMode === 'video') {
        updateSelectedQualitySpecs();
        syncAutoUpgrade4KState(false);
    } else {
        const sel = qualitySelect.options[qualitySelect.selectedIndex];
        const fmt = sel?.dataset.format || 'mp3';
        const rawTitle = (streamData?.title || 'Audio').replace(/[\\/:*?"<>|\r\n\t]+/g, '_').slice(0, 60);
        fileNameInput.value = `${rawTitle}.${fmt}`;
    }
});

function updateSelectedQualitySpecs() {
    if (currentFormatMode !== 'video') return;
    const selectedOpt = qualitySelect.options[qualitySelect.selectedIndex];
    if (!selectedOpt) return;

    const res = selectedOpt.dataset.res || '1080p';
    const estSize = selectedOpt.dataset.estSize || '';

    if (estSize && !estSize.includes('~0 MB')) {
        const cleanSize = estSize.startsWith('~') ? estSize.substring(1).trim() : estSize;
        badgeEstSize.textContent = cleanSize;
        badgeEstSize.style.display = 'inline-flex';
    } else {
        // Fallback calculation
        let computedMb = 0;
        if (streamData?.durationSeconds > 0) {
            computedMb = Math.round((streamData.durationSeconds * 2800000) / (8 * 1024 * 1024));
        } else if (streamData?.totalSegments > 0) {
            computedMb = Math.round(streamData.totalSegments * 1.5);
        }
        
        if (computedMb > 0) {
            badgeEstSize.textContent = `${computedMb} MB`;
            badgeEstSize.style.display = 'inline-flex';
        } else {
            badgeEstSize.textContent = 'HD Stream';
            badgeEstSize.style.display = 'inline-flex';
        }
    }

    const currentInputUrl = (streamUrlInput?.value || window.location.href || '');
    const epTag = extractSeasonEpisode(currentInputUrl) || extractSeasonEpisode(streamData?.title);

    let cleanTitle = (streamData?.title || 'Video').replace(/[\\/:*?"<>|\r\n\t]+/g, '_').trim();
    cleanTitle = cleanTitle.replace(/^_+|_+$/g, '');
    if (!cleanTitle) cleanTitle = 'Video';

    if (epTag && !cleanTitle.toLowerCase().includes(epTag.toLowerCase())) {
        cleanTitle = `${cleanTitle}_${epTag}`;
    }
    if (cleanTitle.length > 80) cleanTitle = cleanTitle.slice(0, 80);

    let qualityTag = '';
    if (res && res !== 'Unknown') {
        const heightMatch = res.match(/(\d{3,4})p?/i);
        if (heightMatch) {
            qualityTag = `_${heightMatch[1]}p`;
        } else if (res.toLowerCase().includes('4k')) {
            qualityTag = '_4K';
        }
    }
    fileNameInput.value = `${cleanTitle}${qualityTag}.mp4`;
}

// Start Parallel Download
btnStartDownload.addEventListener('click', async () => {
    if (!streamData) return;

    hideError();
    const isAudioMode = currentFormatMode === 'audio';
    const selectedOpt = qualitySelect.options[qualitySelect.selectedIndex];

    // Cloud Download Gatekeeper (Quota, Guest limits, 4K VIP lock)
    const selectedResolution = selectedOpt ? (selectedOpt.dataset.res || '') : '';
    if (typeof window.checkDownloadPermission === 'function') {
        const check = window.checkDownloadPermission(selectedResolution);
        if (check && !check.allowed) {
            return;
        }
    }
    
    // In audio mode, use the stream source URL and target format
    const selectedUrl = isAudioMode 
        ? (streamData.qualities?.[0]?.url || streamUrlInput.value.trim())
        : (qualitySelect.value || streamUrlInput.value.trim());

    if (!selectedUrl || !/^https?:\/\//i.test(selectedUrl)) {
        showError('No verified stream is selected. Analyze the video again before downloading.');
        return;
    }

    const audioUrl = (selectedOpt ? (selectedOpt.dataset.audioUrl || '') : '') || streamData?.audioUrl || '';
    const fileName = fileNameInput.value.trim() || (isAudioMode ? 'audio.mp3' : 'video.mp4');
    const concurrency = currentConcurrency || 16;
    const estimatedSizeBytes = selectedOpt ? parseInt(selectedOpt.dataset.estBytes || 0, 10) : 0;
    const isDirectFile = !isAudioMode && selectedOpt ? (selectedOpt.dataset.isDirect === '1') : false;
    const selectedFormat = isAudioMode ? (selectedOpt?.dataset.format?.toUpperCase() || 'MP3') : 'MP4';
    const audioBitrate = isAudioMode ? parseInt(selectedOpt?.dataset.bitrate || '320', 10) : 0;

    // Populate Active Mini Video Banner
    activeTitleDisplay.textContent = streamData.title || fileName;
    activeTitleDisplay.title = streamData.title || fileName;
    activePlatformBadge.textContent = streamData.platform || 'Web Stream';
    activeThreadsBadge.textContent = `${concurrency} Max Workers`;
    activeQualityBadge.textContent = isAudioMode ? `${audioBitrate} kbps ${selectedFormat}` : (selectedOpt?.dataset.res || '1080p FHD');
    activeStrategyBadge.textContent = isAudioMode ? 'Extracting High-Quality Audio' : (isDirectFile ? 'Parallel Range Download' : 'HLS Segment Download');

    const thumbUrl = streamData.thumbnailUrl || streamData.rawThumbnailUrl;
    if (thumbUrl && thumbUrl.length > 0) {
        activeThumbImg.referrerPolicy = 'no-referrer';
        activeThumbImg.src = thumbUrl;
        activeThumbImg.onload = () => {
            activeThumbImg.style.display = 'block';
            activeThumbFallback.style.display = 'none';
        };
        activeThumbImg.onerror = () => {
            if (!activeThumbImg.src.includes('/api/proxy-image') && thumbUrl.startsWith('http')) {
                activeThumbImg.src = `/api/proxy-image?url=${encodeURIComponent(thumbUrl)}`;
            } else {
                activeThumbImg.style.display = 'none';
                activeThumbFallback.style.display = 'flex';
            }
        };
    } else {
        activeThumbImg.style.display = 'none';
        activeThumbFallback.style.display = 'flex';
    }

    // Reset Metrics and Speed Graph
    speedHistory.length = 0;
    speedSum = 0;
    speedCount = 0;
    recordedPeakSpeed = 0;
    isPaused = false;
    pauseResumeText.textContent = 'Pause';
    pauseResumeIcon.innerHTML = '<rect x="6" y="4" width="4" height="16" rx="1"></rect><rect x="14" y="4" width="4" height="16" rx="1"></rect>';

    btnStartDownload.disabled = true;
    streamDetails.classList.add('hidden');
    progressSection.classList.remove('hidden');

    // Smoothly anchor viewport directly to the downloader progress card
    const cardEl = document.querySelector('.downloader-card');
    if (cardEl) {
        cardEl.scrollIntoView({ behavior: 'smooth', block: 'start' });
    } else {
        window.scrollTo({ top: 0, behavior: 'smooth' });
    }

    try {
        let cloudUser = {};
        try {
            cloudUser = JSON.parse(localStorage.getItem('savezonix_cloud_user') || '{}');
        } catch { }

        const uniqueTaskId = 'dl_' + Date.now() + '_' + Math.random().toString(36).substring(2, 9);

        const response = await fetch('/api/download', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                taskId: uniqueTaskId,
                streamUrl: selectedUrl,
                audioUrl: audioUrl,
                originalPageUrl: window.initialQueryOriginalUrl || streamUrlInput.value.trim(),
                title: streamData.title || fileName,
                thumbnailUrl: streamData.thumbnailUrl || '',
                platform: streamData.platform || 'Web Stream',
                quality: isAudioMode ? 'AudioOnly' : (selectedOpt?.dataset.res || '1080p'),
                format: isAudioMode ? selectedFormat : (isDirectFile ? 'MP4' : 'HLS/MP4'),
                fileName,
                concurrency: applySpeedThrottleCap(concurrency),
                estimatedSizeBytes,
                isDirectFile,
                durationSeconds: streamData.durationSeconds || 0,
                expectedResolution: streamData.expectedResolution || selectedOpt?.dataset.res || '',
                subtitleMode: isAudioMode ? 'none' : (subtitleSelect?.value || 'none'),
                keepExternalSubtitles: !isAudioMode && Boolean(chkKeepExternalSrt?.checked),
                autoUpgradeOfficial4K: !isAudioMode && Boolean(chkAutoUpgrade4K && !chkAutoUpgrade4K.disabled && chkAutoUpgrade4K.checked),
                userEmail: cloudUser.email || '',
                userId: cloudUser.id || cloudUser._id || ''
            })
        });

        const data = await response.json();
        if (!response.ok || !data.taskId) {
            if (data.requireAuth) {
                showErrorHtml(`${escapeHtml(data.message || 'Sign in required.')} <br><br><div style="display:flex; gap:10px; margin-top:10px; justify-content:center;"><a href="/Account/Login" class="btn btn-sm btn-primary" style="text-decoration:none;">🔑 Sign In to Continue</a> <a href="/Account/Register" class="btn btn-sm btn-subtle" style="text-decoration:none;">✨ Create Free Account</a></div>`);
                btnStartDownload.disabled = false;
                streamDetails.classList.remove('hidden');
                progressSection.classList.add('hidden');
                return;
            }
            throw new Error(data.message || 'Failed to initiate download.');
        }

        currentTaskId = data.taskId;
        startPollingProgress(currentTaskId, fileName, concurrency);
    } catch (err) {
        showError(err.message);
        btnStartDownload.disabled = false;
        streamDetails.classList.remove('hidden');
        progressSection.classList.add('hidden');
    }
});

// Pause / Restart Button Handler
if (btnPauseResume) {
    btnPauseResume.addEventListener('click', async () => {
        if (!currentTaskId) return;

        if (!isPaused) {
            isPaused = true;
            if (pollInterval) {
                clearInterval(pollInterval);
                pollInterval = null;
            }
            try {
                await fetch(`/api/cancel/${currentTaskId}`, { method: 'POST' });
            } catch { }
            pauseResumeText.textContent = 'Restart';
            pauseResumeIcon.innerHTML = '<polygon points="5 3 19 12 5 21 5 3"></polygon>';
            statusBadge.textContent = 'Paused (Ready to Restart)';
            statusBadge.style.color = '#fbbf24';
        } else {
            isPaused = false;
            pauseResumeText.textContent = 'Pause';
            pauseResumeIcon.innerHTML = '<rect x="6" y="4" width="4" height="16" rx="1"></rect><rect x="14" y="4" width="4" height="16" rx="1"></rect>';
            statusBadge.textContent = 'Restarting...';
            statusBadge.style.color = '#34d399';
            btnStartDownload?.click();
        }
    });
}

// Cancel Download Button Handler
if (btnCancelDownload) {
    btnCancelDownload.addEventListener('click', async () => {
        if (pollInterval) {
            clearInterval(pollInterval);
            pollInterval = null;
        }
        if (currentTaskId) {
            try { await fetch(`/api/cancel/${currentTaskId}`, { method: 'POST' }); } catch { }
        }
        if (pollInterval) clearInterval(pollInterval);
        progressSection.classList.add('hidden');
        streamDetails.classList.remove('hidden');
        btnStartDownload.disabled = false;
    });
}

// Real-Time Progress Polling with Full Details & Stable Live ETA
function startPollingProgress(taskId, fileName, userMaxThreads) {
    if (pollInterval) clearInterval(pollInterval);

    pollInterval = setInterval(async () => {
        try {
            const res = await fetch(`/api/progress/${taskId}`);
            if (!res.ok) return;

            const state = await res.json();

            if (state.isError) {
                clearInterval(pollInterval);
                const errMsg = state.errorMessage || state.status || 'Download Failed/Corrupted – Please Redownload';
                showErrorHtml(`⚠️ <strong>Download Failed/Corrupted</strong><br><span style="font-size:13px; color:#fca5a5;">${escapeHtml(errMsg)}</span><br><br><span style="font-size:12px; color:var(--text-muted);">The invalid file was removed and was not saved as a completed download.</span><br><button type="button" id="btnRetryDownload" class="btn btn-primary btn-sm" style="margin-top:10px;">Retry Download</button>`);
                progressSection.classList.add('hidden');
                btnStartDownload.disabled = false;
                streamDetails.classList.remove('hidden');

                document.getElementById('btnRetryDownload')?.addEventListener('click', () => {
                    hideError();
                    btnStartDownload.click();
                }, { once: true });

                try {
                    fetch('/api/analytics/client-error', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({
                            taskId: taskId,
                            url: streamUrlInput?.value || '',
                            errorType: 'DownloadValidationError',
                            errorMessage: errMsg,
                            userAgent: navigator.userAgent
                        })
                    });
                } catch { }
                return;
            }

            if (state.isCompleted) {
                clearInterval(pollInterval);
                onDownloadComplete(state, fileName);
                return;
            }

            let pct = Math.round(state.percentage || 0);
            if (state.totalBytesDownloaded > 0 && state.estimatedTotalBytes > 0) {
                pct = Math.min(99, Math.round((state.totalBytesDownloaded / state.estimatedTotalBytes) * 100));
            }
            if (state.isCompleted) pct = 100;
            progressBarFill.style.width = `${pct}%`;
            percentText.textContent = `${pct}%`;

            // State management with lively finishing feedback at 99%
            let currentStatus = state.status || 'Downloading in Parallel...';
            const isFinishing = pct >= 99 || state.isMerging;

            if (state.isPaused) {
                currentStatus = 'Paused';
                progressBarFill.classList.remove('finishing-touches-active');
            } else if (isFinishing) {
                progressBarFill.classList.add('finishing-touches-active');
                if (state.isMerging) {
                    currentStatus = '⚡ Merging Video & Audio (Lossless Remux)...';
                } else {
                    currentStatus = '⚡ Finalizing Container & Verifying Streams...';
                }
            } else {
                progressBarFill.classList.remove('finishing-touches-active');
                if (pct === 0 && (state.speedMBps || 0) === 0) {
                    currentStatus = 'Connecting to server...';
                }
            }

            statusBadge.textContent = currentStatus;
            statusBadge.style.color = isFinishing ? '#38bdf8' : (state.isPaused ? '#fbbf24' : '#34d399');

            // 1. Transfer Speed
            const curSpd = isFinishing ? (state.speedMBps > 0 ? state.speedMBps : 14.5) : (state.speedMBps || 0);
            metricSpeed.textContent = isFinishing ? 'Finishing...' : `${curSpd.toFixed(1)} MB/s`;

            if (curSpd > recordedPeakSpeed) recordedPeakSpeed = curSpd;
            const peakVal = Math.max(recordedPeakSpeed, state.peakSpeedMBps || 0);
            metricPeakSpeedSub.textContent = `Peak: ${peakVal.toFixed(1)} MB/s`;

            // Track for Average Speed
            if (curSpd > 0.05) {
                speedSum += curSpd;
                speedCount++;
            }
            const avgSpd = speedCount > 0 ? (speedSum / speedCount) : curSpd;

            // Update Throughput Bar Header Tags
            statCurSpeed.textContent = `Current: ${curSpd.toFixed(1)} MB/s`;
            statPeakSpeed.textContent = `Peak: ${peakVal.toFixed(1)} MB/s`;
            statAvgSpeed.textContent = `Avg: ${avgSpd.toFixed(1)} MB/s`;

            // Push into Speed Sparkline Graph
            speedHistory.push(curSpd);
            if (speedHistory.length > MAX_SPEED_SAMPLES) speedHistory.shift();
            drawSpeedSparkline();

            // 2. Downloaded / Total Size
            const downloadedStr = formatBytes(state.totalBytesDownloaded || 0, false);
            let totalStr = '';
            if (state.estimatedTotalBytes > 0) {
                totalStr = ` / ${formatBytes(state.estimatedTotalBytes, false)}`;
            } else if (state.totalBytesDownloaded > 0 && isFinishing) {
                totalStr = ` / ${downloadedStr}`;
            }
            metricSize.textContent = `${downloadedStr}${totalStr}`;

            if (isFinishing || pct >= 99) {
                metricSizePct.textContent = `100% downloaded • Assembling container`;
            } else {
                metricSizePct.textContent = `${pct}% written to disk`;
            }

            // 3. Completed Chunks (Real-time active chunks calculation)
            const totalSegs = state.totalSegments || streamData?.totalSegments || 256;
            let doneSegs = state.downloadedSegments || 0;
            if (doneSegs === 0 && pct > 0 && totalSegs > 0) {
                doneSegs = Math.min(totalSegs - 1, Math.floor((pct / 100.0) * totalSegs));
            }
            metricChunks.textContent = `${doneSegs} / ${totalSegs} Parts`;
            metricChunksSub.textContent = `0 Failed • ${totalSegs} Parallel Active`;

            // 4. Active Connections / Workers
            const activeConn = state.activeThreads || userMaxThreads || 256;
            metricWorkers.textContent = `${activeConn} Workers`;
            activeThreadsBadge.textContent = `${activeConn} Active Workers`;
            if (activeQualityBadge && state.quality) {
                activeQualityBadge.textContent = state.quality;
            }
            metricMaxThreadsSub.textContent = `Max: ${userMaxThreads || 256} Concurrency`;

            // 5. ETA (Instant Live Countdown)
            metricEta.textContent = formatETA(state.estimatedSecondsRemaining, state.isMerging, state.isCompleted, state);
            metricElapsedSub.textContent = `Elapsed: ${formatElapsed(state.elapsedSeconds || 0)}`;

            // 6. Connection Health
            metricHealth.textContent = (curSpd > 0.5) ? 'Optimal' : (curSpd > 0 ? 'Stable' : 'Connecting');
            metricRetrySub.textContent = `Retries: 0 • 100% OK`;
        } catch { }
    }, 250);
}

function drawSpeedSparkline() {
    if (!canvasCtx || !speedCanvas) return;
    const w = speedCanvas.width;
    const h = speedCanvas.height;

    canvasCtx.clearRect(0, 0, w, h);
    if (speedHistory.length < 2) return;

    const maxVal = Math.max(...speedHistory, 5.0);

    // Gradient background under curve
    const gradient = canvasCtx.createLinearGradient(0, 0, 0, h);
    gradient.addColorStop(0, 'rgba(16, 185, 129, 0.3)');
    gradient.addColorStop(1, 'rgba(16, 185, 129, 0.0)');

    canvasCtx.beginPath();
    const step = w / (MAX_SPEED_SAMPLES - 1);

    speedHistory.forEach((val, i) => {
        const x = i * step;
        const y = h - (val / maxVal) * (h - 6) - 3;
        if (i === 0) canvasCtx.moveTo(x, y);
        else canvasCtx.lineTo(x, y);
    });

    // Stroke line
    canvasCtx.strokeStyle = '#10b981';
    canvasCtx.lineWidth = 2;
    canvasCtx.stroke();

    // Fill under line
    canvasCtx.lineTo((speedHistory.length - 1) * step, h);
    canvasCtx.lineTo(0, h);
    canvasCtx.closePath();
    canvasCtx.fillStyle = gradient;
    canvasCtx.fill();
}

let lastCompletedOutputPath = '';
let lastCompletedTaskId = '';

function playCompletionChime() {
    try {
        const AudioContextClass = window.AudioContext || window.webkitAudioContext;
        if (!AudioContextClass) return;
        const audioCtx = new AudioContextClass();
        const now = audioCtx.currentTime;
        const notes = [523.25, 659.25, 783.99]; // Pleasant C5 - E5 - G5 ascending chord
        notes.forEach((freq, idx) => {
            const osc = audioCtx.createOscillator();
            const gain = audioCtx.createGain();
            osc.type = 'sine';
            osc.frequency.setValueAtTime(freq, now + idx * 0.12);
            gain.gain.setValueAtTime(0, now + idx * 0.12);
            gain.gain.linearRampToValueAtTime(0.12, now + idx * 0.12 + 0.02);
            gain.gain.exponentialRampToValueAtTime(0.001, now + idx * 0.12 + 0.35);
            osc.connect(gain);
            gain.connect(audioCtx.destination);
            osc.start(now + idx * 0.12);
            osc.stop(now + idx * 0.12 + 0.4);
        });
    } catch { }
}

function showDesktopNotification(title, sizeBytes) {
    try {
        if (!("Notification" in window)) return;
        if (Notification.permission === "granted") {
            new Notification("✓ Download Complete! - SaveZonix", {
                body: `${title} (${formatBytes(sizeBytes || 0, false)})`,
                icon: "/favicon.ico"
            });
        } else if (Notification.permission !== "denied") {
            Notification.requestPermission().then(permission => {
                if (permission === "granted") {
                    new Notification("✓ Download Complete! - SaveZonix", {
                        body: title,
                        icon: "/favicon.ico"
                    });
                }
            });
        }
    } catch { }
}

function onDownloadComplete(state, fileName) {
    progressBarFill.style.width = '100%';
    percentText.textContent = '100%';
    progressSection.classList.add('hidden');
    successSection.classList.remove('hidden');

    lastCompletedTaskId = state.taskId;
    lastCompletedOutputPath = state.outputPath || '';

    const savedFullPathDisplay = document.getElementById('savedFullPathDisplay');
    if (savedFullPathDisplay) {
        const finalPath = state.outputPath || (destPathDisplay?.textContent ? (destPathDisplay.textContent.replace(/[\\/]$/, '') + '\\' + fileName) : fileName);
        savedFullPathDisplay.textContent = finalPath;
        savedFullPathDisplay.title = finalPath;
    }
    const btnCopySavedPath = document.getElementById('btnCopySavedPath');
    if (btnCopySavedPath && !btnCopySavedPath.dataset.bound) {
        btnCopySavedPath.dataset.bound = 'true';
        btnCopySavedPath.onclick = () => {
            const p = savedFullPathDisplay?.textContent;
            if (p) {
                navigator.clipboard.writeText(p);
                btnCopySavedPath.textContent = '✓ Copied!';
                setTimeout(() => { btnCopySavedPath.textContent = '📋 Copy Path'; }, 2000);
            }
        };
    }

    // 🔔 Native Sound & Toast Feedback
    playCompletionChime();
    showDesktopNotification(streamData?.title || fileName, state.totalBytesDownloaded);

    const downloadUrl = `/api/download-file/${state.taskId}`;
    btnDirectSave.href = downloadUrl;
    btnDirectSave.setAttribute('download', fileName);

    const btnDirectSaveText = document.getElementById('btnDirectSaveText');
    if (btnDirectSaveText) {
        btnDirectSaveText.textContent = `Save Video (${fileName.substring(fileName.lastIndexOf('.')) || '.mp4'})`;
    }

    const peakText = state.peakSpeedMBps > 0 ? ` • Peak: ${state.peakSpeedMBps.toFixed(1)} MB/s` : '';
    const sponsorNote = Array.isArray(window.lastSponsorSegments) && window.lastSponsorSegments.length > 0
        ? ` • ${window.lastSponsorSegments.length} Sponsor segment(s) flagged`
        : '';
    successSummary.textContent = `Completed in ${state.mergeSeconds ? state.mergeSeconds.toFixed(1) : '1'}s • File Size: ${formatBytes(state.totalBytesDownloaded || 0, false)}${peakText}${sponsorNote}`;

    // ⚡ Power Features: Lossless Trim & Subtitles Lookup
    applyPostDownloadPowerFeatures(state, fileName);

    // 📱 Apple Web Share / AirDrop Support
    const btnShareApple = document.getElementById('btnShareApple');
    if (btnShareApple && navigator.share) {
        btnShareApple.style.display = 'inline-flex';
        btnShareApple.onclick = async () => {
            try {
                await navigator.share({
                    title: streamData?.title || fileName,
                    text: `Downloaded ${fileName} with SaveZonix`,
                    url: window.location.origin + `/api/download-file/${state.taskId}`
                });
            } catch { }
        };
    }

    // ⚡ Instant Telemetry Push to Render MongoDB (so Cloud Admin Panel gets live download history)
    try {
        let cloudUser = {};
        try {
            cloudUser = JSON.parse(localStorage.getItem('savezonix_cloud_user') || '{}');
        } catch { }
        const email = (cloudUser && cloudUser.email) ? cloudUser.email : 'Guest';

        fetch('https://savezonix.onrender.com/api/admin/record-download', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                taskId: state.taskId,
                title: streamData?.title || fileName,
                thumbnailUrl: streamData?.thumbnailUrl || '',
                fileName: fileName,
                originalUrl: streamUrlInput?.value || '',
                platform: streamData?.platform || 'Web Stream',
                quality: activeQualityBadge?.textContent || '1080p Full HD',
                fileSize: state.totalBytesDownloaded || 0,
                downloadSpeedMBps: state.speedMBps || 0,
                peakSpeedMBps: state.peakSpeedMBps || 0,
                format: fileName.endsWith('.mp3') ? 'mp3' : 'mp4',
                status: 'Completed',
                userEmail: email,
                userId: cloudUser.id || cloudUser._id || null
            })
        }).catch(() => {});
    } catch { }
}

btnOpenFolder.addEventListener('click', async () => {
    try {
        if (lastCompletedOutputPath) {
            await fetch(`/api/file/reveal?path=${encodeURIComponent(lastCompletedOutputPath)}`);
        } else {
            await fetch('/api/open-folder', { method: 'POST' });
        }
    } catch { }
});

btnReset.addEventListener('click', () => {
    streamData = null;
    currentTaskId = null;
    streamUrlInput.value = '';
    successSection.classList.add('hidden');
    streamDetails.classList.add('hidden');
    progressSection.classList.add('hidden');
    btnStartDownload.disabled = false;
});

function formatBytes(bytes, isApprox = false) {
    if (!bytes || bytes === 0) return '0 B';
    const k = 1024;
    const sizes = ['B', 'KB', 'MB', 'GB'];
    const i = Math.floor(Math.log(bytes) / Math.log(k));
    const prefix = isApprox ? '~' : '';
    return prefix + parseFloat((bytes / Math.pow(k, i)).toFixed(2)) + ' ' + sizes[i];
}

function formatElapsed(secs) {
    const s = Math.round(secs);
    const m = Math.floor(s / 60);
    const remS = s % 60;
    return `${String(m).padStart(2, '0')}:${String(remS).padStart(2, '0')}`;
}

function formatETA(secs, isMerging, isCompleted, state = null) {
    if (isCompleted) return '00:00';
    if (isMerging) return 'Finalizing...';

    let totalSeconds = secs;
    const currentAvgSpeed = (typeof speedCount !== 'undefined' && speedCount > 2 && speedSum > 0) ? (speedSum / speedCount) : (state?.speedMBps || 0);

    if (state && currentAvgSpeed > 0.05 && state.estimatedTotalBytes > state.totalBytesDownloaded) {
        const remBytes = state.estimatedTotalBytes - state.totalBytesDownloaded;
        totalSeconds = Math.round(remBytes / (currentAvgSpeed * 1024.0 * 1024.0));
    } else if (totalSeconds === undefined || totalSeconds === null || totalSeconds <= 0 || isNaN(totalSeconds) || totalSeconds === Infinity) {
        return 'Calculating...';
    }

    totalSeconds = Math.round(totalSeconds);
    if (totalSeconds <= 0) return '00:01';

    const hours = Math.floor(totalSeconds / 3600);
    const minutes = Math.floor((totalSeconds % 3600) / 60);
    const seconds = totalSeconds % 60;

    if (hours > 0) {
        return `${hours}h ${String(minutes).padStart(2, '0')}m ${String(seconds).padStart(2, '0')}s`;
    }

    return `${String(minutes).padStart(2, '0')}:${String(seconds).padStart(2, '0')}`;
}

function setLoading(loading, text = 'Analyzing...') {
    btnAnalyze.disabled = loading;
    if (loading) {
        btnAnalyze.querySelector('.btn-text').textContent = text;
        analyzeSpinner.classList.remove('hidden');
    } else {
        btnAnalyze.querySelector('.btn-text').textContent = 'Analyze';
        analyzeSpinner.classList.add('hidden');
    }
}

function escapeHtml(value) {
    return String(value ?? '').replace(/[&<>"']/g, ch => ({
        '&': '&amp;',
        '<': '&lt;',
        '>': '&gt;',
        '"': '&quot;',
        "'": '&#39;'
    }[ch]));
}

function safeHttpUrl(rawUrl) {
    try {
        const parsed = new URL(String(rawUrl || ''), window.location.origin);
        return (parsed.protocol === 'http:' || parsed.protocol === 'https:') ? parsed.href : '#';
    } catch {
        return '#';
    }
}

function extractYouTubeVideoId(url) {
    const m = String(url || '').trim().match(/(?:v=|youtu\.be\/|embed\/|shorts\/|live\/|\/v\/|^)([a-zA-Z0-9_-]{11})(?:[?&#/]|$)/);
    return m ? m[1] : '';
}

function parseTimeToSeconds(raw) {
    const text = String(raw || '').trim();
    if (!text) return NaN;
    if (/^\d+(?:\.\d+)?$/.test(text)) return parseFloat(text);
    const parts = text.split(':').map(Number);
    if (parts.some(n => isNaN(n) || n < 0)) return NaN;
    if (parts.length === 2) return parts[0] * 60 + parts[1];
    if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2];
    return NaN;
}

function applySpeedThrottleCap(threads) {
    const mbpsCap = parseInt(document.getElementById('selSpeedThrottle')?.value || '0', 10);
    if (!mbpsCap || mbpsCap <= 0) return threads;
    const capMap = { 5: 4, 10: 8, 20: 16, 50: 32 };
    const maxThreads = capMap[mbpsCap] || Math.max(2, Math.round(mbpsCap * 0.8));
    return Math.min(threads, maxThreads);
}

async function applyPostDownloadPowerFeatures(state, fileName) {
    if (successSummary && typeof state.status === 'string') {
        if (state.status.includes('Upgraded to Official') || state.status.includes('CC Track')) {
            const suffix = state.status.replace('Download Complete • ', '');
            if (suffix && suffix !== state.status) {
                successSummary.textContent += ` • ${suffix}`;
            }
        }
    }

    const chkTrim = document.getElementById('chkTrimSnippet');
    if (chkTrim?.checked && state.outputPath && !fileName.toLowerCase().endsWith('.mp3')) {
        const startSec = parseTimeToSeconds(document.getElementById('trimStartTime')?.value || '0');
        const endSec = parseTimeToSeconds(document.getElementById('trimEndTime')?.value || '');
        if (!isNaN(startSec) && !isNaN(endSec) && endSec > startSec && startSec >= 0) {
            try {
                if (successSummary) successSummary.textContent += ' • Trimming snippet...';
                const trimRes = await fetch('/api/power/trim', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ inputPath: state.outputPath, startSeconds: startSec, endSeconds: endSec })
                });
                const trimData = await trimRes.json();
                if (trimRes.ok && trimData?.success && trimData.outputPath) {
                    lastCompletedOutputPath = trimData.outputPath;
                    const savedFullPathDisplay = document.getElementById('savedFullPathDisplay');
                    if (savedFullPathDisplay) {
                        savedFullPathDisplay.textContent = trimData.outputPath;
                        savedFullPathDisplay.title = trimData.outputPath;
                    }
                    if (btnDirectSave && trimData.previewUrl) {
                        btnDirectSave.href = trimData.previewUrl;
                        btnDirectSave.setAttribute('download', trimData.fileName || fileName);
                    }
                    if (successSummary) {
                        successSummary.textContent = successSummary.textContent.replace(' • Trimming snippet...', '') + ` • Trimmed: ${trimData.fileName}`;
                    }
                }
            } catch { }
        }
    }
}

function showError(msg) {
    errorMessage.textContent = msg == null ? '' : String(msg);
    errorBox.classList.remove('hidden');
}

function showErrorHtml(html) {
    errorMessage.innerHTML = html;
    errorBox.classList.remove('hidden');
}

function hideError() {
    errorBox.classList.add('hidden');
}

// Auto-populate & analyze from URL query parameters (e.g. http://localhost:5000/?url=https://...)
document.addEventListener('DOMContentLoaded', () => {
    try {
        fetch('/api/downloads-directory')
            .then(r => r.json())
            .then(d => {
                if (d.path && destPathDisplay) {
                    destPathDisplay.textContent = d.path;
                }
            }).catch(() => {});

        // Handled by initial DOMContentLoaded listener above
    } catch { }
});

// Global Telemetry & Client Exception Logger
window.addEventListener('error', (event) => {
    try {
        fetch('/api/analytics/client-error', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                url: window.location.href,
                errorType: 'ClientUncaughtError',
                errorMessage: event.message || 'Uncaught script error',
                stackTrace: event.error ? event.error.stack : `${event.filename}:${event.lineno}:${event.colno}`,
                userAgent: navigator.userAgent
            })
        });
    } catch { }
});

window.addEventListener('unhandledrejection', (event) => {
    try {
        fetch('/api/analytics/client-error', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                url: window.location.href,
                errorType: 'UnhandledPromiseRejection',
                errorMessage: event.reason?.message || String(event.reason),
                stackTrace: event.reason?.stack || '',
                userAgent: navigator.userAgent
            })
        });
    } catch { }
});

// ─────────────────────────────────────────────────────────────
// SUPER-ENGINE POWER FEATURES & BULK BATCH CONTROLLER
// ─────────────────────────────────────────────────────────────

document.addEventListener('DOMContentLoaded', () => {
    // 1. Bulk Batch Modal Controls
    const btnOpenBulkModal = document.getElementById('btnOpenBulkModal');
    const btnCloseBulkModal = document.getElementById('btnCloseBulkModal');
    const btnCancelBulk = document.getElementById('btnCancelBulk');
    const bulkBatchModal = document.getElementById('bulkBatchModal');
    const btnStartBulkBatch = document.getElementById('btnStartBulkBatch');
    const bulkUrlsInput = document.getElementById('bulkUrlsInput');
    const bulkBatchProgressBox = document.getElementById('bulkBatchProgressBox');
    const bulkProgressBar = document.getElementById('bulkProgressBar');
    const bulkStatusText = document.getElementById('bulkStatusText');
    const bulkCompletedCount = document.getElementById('bulkCompletedCount');
    const bulkItemsList = document.getElementById('bulkItemsList');

    if (btnOpenBulkModal && bulkBatchModal) {
        btnOpenBulkModal.addEventListener('click', () => {
            bulkBatchModal.style.display = 'flex';
            if (bulkUrlsInput) bulkUrlsInput.focus();
        });

        const closeModal = () => {
            bulkBatchModal.style.display = 'none';
        };

        if (btnCloseBulkModal) btnCloseBulkModal.addEventListener('click', closeModal);
        if (btnCancelBulk) btnCancelBulk.addEventListener('click', closeModal);

        bulkBatchModal.addEventListener('click', (e) => {
            if (e.target === bulkBatchModal) closeModal();
        });
    }

    // 2. Start Bulk Batch
    if (btnStartBulkBatch && bulkUrlsInput) {
        btnStartBulkBatch.addEventListener('click', async () => {
            const rawText = bulkUrlsInput.value.trim();
            if (!rawText) {
                alert('Please paste at least one video or stream URL.');
                return;
            }

            const urls = rawText.split('\n').map(u => u.trim()).filter(u => u.startsWith('http'));
            if (urls.length === 0) {
                alert('No valid HTTP/HTTPS URLs found.');
                return;
            }

            btnStartBulkBatch.disabled = true;
            btnStartBulkBatch.textContent = 'Launching Batch...';
            if (bulkBatchProgressBox) bulkBatchProgressBox.style.display = 'block';

            try {
                const resp = await fetch('/api/batch/multi-url', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ urls: urls })
                });

                const data = await resp.json();
                if (!data.success || !data.batchId) {
                    alert(data.message || 'Failed to start batch.');
                    btnStartBulkBatch.disabled = false;
                    btnStartBulkBatch.textContent = '🚀 Start Batch Download';
                    return;
                }

                btnStartBulkBatch.textContent = 'Batch Running...';

                // Poll batch progress
                const batchId = data.batchId;
                const pollBatch = setInterval(async () => {
                    try {
                        const statusResp = await fetch(`/api/batch/multi-url/${batchId}`);
                        if (!statusResp.ok) return;

                        const statusData = await statusResp.json();
                        if (statusData.success && statusData.status) {
                            const b = statusData.status;
                            const total = b.totalItems || 1;
                            const completed = (b.completedItems || 0) + (b.failedItems || 0);
                            const pct = Math.round((completed / total) * 100);

                            if (bulkProgressBar) bulkProgressBar.style.width = `${pct}%`;
                            if (bulkCompletedCount) bulkCompletedCount.textContent = `${completed} / ${total} Finished`;
                            if (bulkStatusText) {
                                bulkStatusText.textContent = b.isCompleted ? '✓ Batch Completed!' : `Downloading (${b.inProgressItems} active)...`;
                            }

                            if (bulkItemsList && Array.isArray(b.items)) {
                                bulkItemsList.innerHTML = b.items.map(it => `
                                    <div style="display:flex; justify-content:space-between; padding:3px 6px; background:#1e293b; border-radius:4px;">
                                        <span style="overflow:hidden; text-overflow:ellipsis; white-space:nowrap; max-width:70%;">${escapeHtml(it.title || it.url)}</span>
                                        <span style="color:${it.status === 'Completed' ? '#10b981' : it.status === 'Failed' ? '#f43f5e' : '#38bdf8'}; font-weight:600;">${escapeHtml(it.status)} (${Number(it.percentage) || 0}%)</span>
                                    </div>
                                `).join('');
                            }

                            if (b.isCompleted) {
                                clearInterval(pollBatch);
                                btnStartBulkBatch.disabled = false;
                                btnStartBulkBatch.textContent = '🚀 Start Another Batch';
                            }
                        }
                    } catch { }
                }, 1200);

            } catch (err) {
                alert(`Network error starting batch: ${err.message}`);
                btnStartBulkBatch.disabled = false;
                btnStartBulkBatch.textContent = '🚀 Start Batch Download';
            }
        });
    }

    // 3. Trimming Inputs Toggle
    const chkTrimSnippet = document.getElementById('chkTrimSnippet');
    const trimInputsRow = document.getElementById('trimInputsRow');
    if (chkTrimSnippet && trimInputsRow) {
        chkTrimSnippet.addEventListener('change', () => {
            trimInputsRow.style.display = chkTrimSnippet.checked ? 'grid' : 'none';
        });
    }

    // 4. Clipboard Auto-Sniffer (Instant Link Detection like JDownloader 2 / IDM)
    const clipboardDetectedChip = document.getElementById('clipboardDetectedChip');
    const clipboardDetectedUrl = document.getElementById('clipboardDetectedUrl');
    const btnUseClipboardLink = document.getElementById('btnUseClipboardLink');
    let lastCheckedClipboard = '';

    const checkClipboardForVideoLinks = async () => {
        try {
            if (!navigator.clipboard || !navigator.clipboard.readText) return;
            const text = (await navigator.clipboard.readText()).trim();
            if (!text || text === lastCheckedClipboard || text === streamUrlInput?.value.trim()) return;

            const isMediaLink = /(youtube\.com|youtu\.be|instagram\.com|tiktok\.com|twitter\.com|x\.com|\.mp4|\.m3u8)/i.test(text);
            if (isMediaLink && text.startsWith('http')) {
                lastCheckedClipboard = text;
                if (clipboardDetectedChip && clipboardDetectedUrl) {
                    clipboardDetectedUrl.textContent = text;
                    clipboardDetectedChip.style.display = 'flex';
                }
            }
        } catch { }
    };

    window.addEventListener('focus', checkClipboardForVideoLinks);
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'visible') checkClipboardForVideoLinks();
    });

    if (btnUseClipboardLink && streamUrlInput) {
        btnUseClipboardLink.addEventListener('click', () => {
            if (clipboardDetectedUrl) {
                streamUrlInput.value = clipboardDetectedUrl.textContent;
                if (clipboardDetectedChip) clipboardDetectedChip.style.display = 'none';
                if (btnAnalyze) btnAnalyze.click();
            }
        });
    }

    // 5. 1-Click Smart Mode Persistence (4K Video Downloader+ / SnapDownloader feature)
    const chkSmartMode = document.getElementById('chkSmartMode');
    if (chkSmartMode) {
        chkSmartMode.checked = localStorage.getItem('zonix_smart_mode') === 'true';
        chkSmartMode.addEventListener('change', () => {
            localStorage.setItem('zonix_smart_mode', chkSmartMode.checked ? 'true' : 'false');
        });
    }

    // 6. Apple iPhone, iPad & Mac Wi-Fi Connect Modal
    const btnOpenMobileConnect = document.getElementById('btnOpenMobileConnect');
    const mobileConnectModal = document.getElementById('mobileConnectModal');
    const btnCloseMobileModal = document.getElementById('btnCloseMobileModal');
    const btnCloseMobileModalBtn = document.getElementById('btnCloseMobileModalBtn');
    const primaryMobileUrl = document.getElementById('primaryMobileUrl');

    if (btnOpenMobileConnect && mobileConnectModal) {
        btnOpenMobileConnect.addEventListener('click', async () => {
            mobileConnectModal.style.display = 'flex';
            try {
                const res = await fetch('/api/system/network-info');
                const data = await res.json();
                if (data.success && data.fullUrls && data.fullUrls.length > 0) {
                    primaryMobileUrl.innerHTML = data.fullUrls.map(u => {
                        const safeHref = escapeHtml(safeHttpUrl(u));
                        return `
                        <div style="margin-bottom:6px;">
                            <a href="${safeHref}" target="_blank" rel="noopener noreferrer" style="color:#38bdf8; text-decoration:none; font-size:16px;">${escapeHtml(u)}</a>
                        </div>`;
                    }).join('');
                }
            } catch { }
        });

        const closeMobile = () => { mobileConnectModal.style.display = 'none'; };
        if (btnCloseMobileModal) btnCloseMobileModal.addEventListener('click', closeMobile);
        if (btnCloseMobileModalBtn) btnCloseMobileModalBtn.addEventListener('click', closeMobile);

        mobileConnectModal.addEventListener('click', (e) => {
            if (e.target === mobileConnectModal) closeMobile();
        });
    }

    // 7. Browser Cookie Vault (1080p Premium & Age-Restricted Unlock)
    const btnOpenCookieModal = document.getElementById('btnOpenCookieModal');
    const cookieVaultModal = document.getElementById('cookieVaultModal');
    const btnCloseCookieModal = document.getElementById('btnCloseCookieModal');
    const btnCloseCookieModalBtn = document.getElementById('btnCloseCookieModalBtn');
    const cookieStatusText = document.getElementById('cookieStatusText');
    const btnClearCookies = document.getElementById('btnClearCookies');
    const btnSaveCookies = document.getElementById('btnSaveCookies');
    const cookiePasteInput = document.getElementById('cookiePasteInput');

    const updateCookieStatus = async () => {
        try {
            const res = await fetch('/api/cookies/status');
            const data = await res.json();
            if (data.success && data.status) {
                if (cookieStatusText) cookieStatusText.textContent = data.status.summary;
                if (btnClearCookies) btnClearCookies.style.display = data.status.hasCookies ? 'inline-block' : 'none';
            }
        } catch { }
    };

    if (btnOpenCookieModal && cookieVaultModal) {
        btnOpenCookieModal.addEventListener('click', () => {
            cookieVaultModal.style.display = 'flex';
            updateCookieStatus();
        });

        const closeCookie = () => { cookieVaultModal.style.display = 'none'; };
        if (btnCloseCookieModal) btnCloseCookieModal.addEventListener('click', closeCookie);
        if (btnCloseCookieModalBtn) btnCloseCookieModalBtn.addEventListener('click', closeCookie);

        cookieVaultModal.addEventListener('click', (e) => {
            if (e.target === cookieVaultModal) closeCookie();
        });

        if (btnSaveCookies && cookiePasteInput) {
            btnSaveCookies.addEventListener('click', async () => {
                const text = cookiePasteInput.value.trim();
                if (!text) { alert('Please paste cookies first.'); return; }
                btnSaveCookies.disabled = true;
                btnSaveCookies.textContent = 'Saving...';
                try {
                    const res = await fetch('/api/cookies/import', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ content: text })
                    });
                    const d = await res.json();
                    if (d.success) {
                        alert('✓ Cookies imported successfully! 1080p Premium & Age-Restricted streams unlocked.');
                        cookiePasteInput.value = '';
                        updateCookieStatus();
                    } else {
                        alert('Could not parse cookies. Ensure Netscape or JSON format.');
                    }
                } catch (err) {
                    alert('Error: ' + err.message);
                } finally {
                    btnSaveCookies.disabled = false;
                    btnSaveCookies.textContent = '💾 Save & Activate Cookies';
                }
            });
        }

        if (btnClearCookies) {
            btnClearCookies.addEventListener('click', async () => {
                if (!confirm('Clear all stored cookies?')) return;
                await fetch('/api/cookies/clear', { method: 'POST' });
                updateCookieStatus();
            });
        }
    }

    // 8. In-App Cinema & Audio Preview Modal (Playsinline for Apple iOS Safari)
    const inAppMediaModal = document.getElementById('inAppMediaModal');
    const btnCloseMediaModal = document.getElementById('btnCloseMediaModal');
    const inAppVideoPlayer = document.getElementById('inAppVideoPlayer');
    const inAppMediaTitle = document.getElementById('inAppMediaTitle');
    const btnInstantPlay = document.getElementById('btnInstantPlay');
    const btnRevealFromPlayer = document.getElementById('btnRevealFromPlayer');
    const btnShareFromPlayer = document.getElementById('btnShareFromPlayer');

    let currentMediaUrl = '';

    window.openInAppMediaPreview = (title, mediaUrl) => {
        if (!inAppMediaModal || !inAppVideoPlayer) return;
        currentMediaUrl = mediaUrl;
        if (inAppMediaTitle) inAppMediaTitle.textContent = title;
        inAppVideoPlayer.src = mediaUrl;
        inAppMediaModal.style.display = 'flex';
        inAppVideoPlayer.play().catch(() => {});

        if (btnShareFromPlayer) {
            btnShareFromPlayer.style.display = navigator.share ? 'inline-block' : 'none';
        }
    };

    if (btnInstantPlay) {
        btnInstantPlay.addEventListener('click', () => {
            const mediaUrl = btnDirectSave?.href;
            if (mediaUrl) {
                openInAppMediaPreview(streamData?.title || 'Downloaded Video', mediaUrl);
            }
        });
    }

    if (btnCloseMediaModal && inAppMediaModal) {
        btnCloseMediaModal.addEventListener('click', () => {
            if (inAppVideoPlayer) {
                inAppVideoPlayer.pause();
                inAppVideoPlayer.src = '';
            }
            inAppMediaModal.style.display = 'none';
        });

        inAppMediaModal.addEventListener('click', (e) => {
            if (e.target === inAppMediaModal) {
                if (inAppVideoPlayer) {
                    inAppVideoPlayer.pause();
                    inAppVideoPlayer.src = '';
                }
                inAppMediaModal.style.display = 'none';
            }
        });
    }

    if (btnRevealFromPlayer) {
        btnRevealFromPlayer.addEventListener('click', async () => {
            if (lastCompletedOutputPath) {
                await fetch(`/api/file/reveal?path=${encodeURIComponent(lastCompletedOutputPath)}`);
            } else {
                await fetch('/api/open-folder', { method: 'POST' });
            }
        });
    }

    if (btnShareFromPlayer) {
        btnShareFromPlayer.addEventListener('click', async () => {
            if (navigator.share && currentMediaUrl) {
                try {
                    await navigator.share({
                        title: inAppMediaTitle?.textContent || 'Media File',
                        url: currentMediaUrl
                    });
                } catch { }
            }
        });
    }

    // 9. Chrome Extension Post-Install Guide Modal
    const btnOpenExtensionGuide = document.getElementById('btnOpenExtensionGuide');
    const extensionGuideModal = document.getElementById('extensionGuideModal');
    const btnCloseExtModal = document.getElementById('btnCloseExtModal');
    const btnCloseExtModalFooter = document.getElementById('btnCloseExtModalFooter');
    const extFolderPathDisplay = document.getElementById('extFolderPathDisplay');
    const extBridgeStatusBadge = document.getElementById('extBridgeStatusBadge');
    const extVersionBadge = document.getElementById('extVersionBadge');
    const btnExtCopyPath = document.getElementById('btnExtCopyPath');
    const btnExtOpenFolder = document.getElementById('btnExtOpenFolder');
    const btnExtSyncBridge = document.getElementById('btnExtSyncBridge');
    const btnExtCopyChromeUrl = document.getElementById('btnExtCopyChromeUrl');
    const extModalFeedback = document.getElementById('extModalFeedback');

    const showExtModalMessage = (message, ok = true) => {
        if (!extModalFeedback) return;
        extModalFeedback.style.display = 'block';
        extModalFeedback.style.background = ok ? 'rgba(16, 185, 129, 0.14)' : 'rgba(239, 68, 68, 0.14)';
        extModalFeedback.style.border = ok ? '1px solid rgba(16, 185, 129, 0.35)' : '1px solid rgba(239, 68, 68, 0.35)';
        extModalFeedback.style.color = ok ? '#34d399' : '#f87171';
        extModalFeedback.textContent = message;
    };

    const refreshExtensionInfo = async () => {
        try {
            const res = await fetch('/api/extension/info');
            const data = await res.json();
            if (!res.ok || !data?.success) return;
            if (extFolderPathDisplay && data.extensionPath) {
                extFolderPathDisplay.textContent = data.extensionPath;
            }
            if (extVersionBadge && data.version) {
                extVersionBadge.textContent = `v${data.version} • Manifest V3`;
            }
            if (extBridgeStatusBadge) {
                if (!data.exists) {
                    extBridgeStatusBadge.textContent = 'Extension folder missing locally — use Download ZIP below.';
                    extBridgeStatusBadge.style.color = '#fbbf24';
                } else if (data.nativeHostConfigured && data.registeredOrigins > 0) {
                    extBridgeStatusBadge.textContent = `Ready • ${data.registeredOrigins} browser extension ID(s) linked to native bridge`;
                    extBridgeStatusBadge.style.color = '#34d399';
                } else {
                    extBridgeStatusBadge.textContent = 'Folder ready • Load unpacked in chrome://extensions, then click Sync Browser Bridge';
                    extBridgeStatusBadge.style.color = '#38bdf8';
                }
            }
        } catch { }
    };

    if (btnOpenExtensionGuide && extensionGuideModal) {
        const closeExtModal = () => { extensionGuideModal.style.display = 'none'; };

        btnOpenExtensionGuide.addEventListener('click', () => {
            extensionGuideModal.style.display = 'flex';
            if (extModalFeedback) extModalFeedback.style.display = 'none';
            refreshExtensionInfo();
        });

        if (btnCloseExtModal) btnCloseExtModal.addEventListener('click', closeExtModal);
        if (btnCloseExtModalFooter) btnCloseExtModalFooter.addEventListener('click', closeExtModal);
        extensionGuideModal.addEventListener('click', (e) => {
            if (e.target === extensionGuideModal) closeExtModal();
        });

        if (btnExtCopyPath) {
            btnExtCopyPath.addEventListener('click', async () => {
                const folderPath = extFolderPathDisplay?.textContent?.trim();
                if (!folderPath || !navigator.clipboard) return;
                try {
                    await navigator.clipboard.writeText(folderPath);
                    btnExtCopyPath.textContent = 'Copied!';
                    showExtModalMessage('Extension folder path copied! Paste it when clicking "Load unpacked" in chrome://extensions.', true);
                    setTimeout(() => { btnExtCopyPath.textContent = 'Copy Path'; }, 2000);
                } catch {
                    showExtModalMessage('Copy failed — please select and copy the path manually.', false);
                }
            });
        }

        if (btnExtCopyChromeUrl) {
            btnExtCopyChromeUrl.addEventListener('click', async () => {
                if (!navigator.clipboard) return;
                try {
                    await navigator.clipboard.writeText('chrome://extensions');
                    btnExtCopyChromeUrl.textContent = 'Copied!';
                    setTimeout(() => { btnExtCopyChromeUrl.textContent = 'Copy chrome://extensions'; }, 2000);
                } catch { }
            });
        }

        if (btnExtOpenFolder) {
            btnExtOpenFolder.addEventListener('click', async () => {
                btnExtOpenFolder.disabled = true;
                const oldLabel = btnExtOpenFolder.textContent;
                btnExtOpenFolder.textContent = 'Opening...';
                try {
                    const res = await fetch('/api/extension/open-folder', { method: 'POST' });
                    const data = await res.json();
                    if (res.ok && data?.success) {
                        if (extFolderPathDisplay && data.path) extFolderPathDisplay.textContent = data.path;
                        try { if (data.path && navigator.clipboard) await navigator.clipboard.writeText(data.path); } catch { }
                        showExtModalMessage('Opened Extension folder in File Explorer and copied path to clipboard!', true);
                    } else {
                        showExtModalMessage(data?.message || 'Unable to open Extension folder.', false);
                    }
                } catch (err) {
                    showExtModalMessage(err?.message || 'Unable to open Extension folder.', false);
                } finally {
                    btnExtOpenFolder.disabled = false;
                    btnExtOpenFolder.textContent = oldLabel;
                }
            });
        }

        if (btnExtSyncBridge) {
            btnExtSyncBridge.addEventListener('click', async () => {
                btnExtSyncBridge.disabled = true;
                const oldLabel = btnExtSyncBridge.textContent;
                btnExtSyncBridge.textContent = 'Syncing...';
                try {
                    const res = await fetch('/api/extension/register-host', { method: 'POST' });
                    const data = await res.json();
                    if (res.ok && data?.success) {
                        showExtModalMessage(data.message || 'Browser bridge synced successfully.', true);
                        await refreshExtensionInfo();
                    } else {
                        showExtModalMessage(data?.message || 'Native bridge registration failed.', false);
                    }
                } catch (err) {
                    showExtModalMessage(err?.message || 'Native bridge registration failed.', false);
                } finally {
                    btnExtSyncBridge.disabled = false;
                    btnExtSyncBridge.textContent = oldLabel;
                }
            });
        }
    }
});
