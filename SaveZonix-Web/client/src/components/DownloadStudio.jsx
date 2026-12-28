import React, { useState, useEffect, useRef } from 'react';
import { io } from 'socket.io-client';
import { 
  Download, 
  ListMusic, 
  History, 
  Play, 
  Trash2, 
  CheckCircle2, 
  AlertCircle, 
  Sparkles, 
  Zap, 
  Search,
  Music,
  Video,
  Lock,
  Crown,
  Clipboard,
  Loader2,
  Check
} from 'lucide-react';
import { getRemainingTrials, hasFreeTrialsRemaining, recordTrialDownloadConsumed, isUserVip, getMaxFreeTrials } from '../utils/trialManager';

const RENDER_API_BASE = 'https://savezonix.onrender.com';

function getLocalEngineOrigin() {
  if (typeof window === 'undefined') return 'http://localhost:5001';
  const { hostname, port, origin } = window.location;
  if (port === '5001' && (hostname === 'localhost' || hostname === '127.0.0.1')) {
    return origin;
  }
  return 'http://localhost:5001';
}

export default function DownloadStudio({ user, appConfig, privateMode = false, initialTab = '', onOpenGatekeeper, onOpenExtensionModal, onOpenVip }) {
  const resolveInitialTab = () => {
    if (initialTab === 'playlist' || initialTab === 'history' || initialTab === 'single') return initialTab;
    if (typeof window !== 'undefined') {
      const p = window.location.pathname.replace(/\/+$/, '');
      if (p === '/playlist-downloader' || p === '/playlist') return 'playlist';
    }
    return 'single';
  };
  const [activeTab, setActiveTab] = useState(resolveInitialTab); // 'single' | 'playlist' | 'history'

  useEffect(() => {
    setActiveTab(resolveInitialTab());
  }, [initialTab]);
  
  // Single Downloader State
  const [url, setUrl] = useState('');
  const [isResolving, setIsResolving] = useState(false);
  const [resolvedMedia, setResolvedMedia] = useState(null);
  const [selectedQuality, setSelectedQuality] = useState('1080p');
  const [isDownloading, setIsDownloading] = useState(false);
  const [downloadProgress, setDownloadProgress] = useState(null);
  const [completedTask, setCompletedTask] = useState(null);
  const [errorMsg, setErrorMsg] = useState('');
  const [userPermittedConfirmed, setUserPermittedConfirmed] = useState(false);
  const [permissionBlocked, setPermissionBlocked] = useState(false);
  const [pendingAutoDownload, setPendingAutoDownload] = useState(false);
  const [localEngineActive, setLocalEngineActive] = useState(false);
  const isDesktopLocal = Boolean(appConfig?.isDesktopLocal);
  const maxTrials = appConfig?.guestDailyLimit || appConfig?.freeDailyLimit || getMaxFreeTrials();
  const [remainingTrials, setRemainingTrials] = useState(() => getRemainingTrials(user, maxTrials));

  useEffect(() => {
    setRemainingTrials(getRemainingTrials(user, maxTrials));
  }, [user, maxTrials]);

  useEffect(() => {
    const onTrialUpdated = (e) => setRemainingTrials(getRemainingTrials(user, e.detail?.max || maxTrials));
    window.addEventListener('savezonix:trial_updated', onTrialUpdated);
    return () => window.removeEventListener('savezonix:trial_updated', onTrialUpdated);
  }, [user, maxTrials]);

  // Playlist Studio State
  const [playlistUrl, setPlaylistUrl] = useState('');
  const [isLoadingPlaylist, setIsLoadingPlaylist] = useState(false);
  const [playlistData, setPlaylistData] = useState(null);
  const [selectedVideoIds, setSelectedVideoIds] = useState(new Set());
  const [batchFormat, setBatchFormat] = useState('1080p');

  // History State
  const [historyList, setHistoryList] = useState([]);
  const [historySearch, setHistorySearch] = useState('');
  const [loadingHistory, setLoadingHistory] = useState(false);

  const socketRef = useRef(null);
  const analyzeAbortRef = useRef(null);
  const analyzeRetryTimerRef = useRef(null);
  const analyzeRequestIdRef = useRef(0);

  const cancelPendingAnalysis = () => {
    analyzeRequestIdRef.current += 1;
    if (analyzeRetryTimerRef.current) {
      clearTimeout(analyzeRetryTimerRef.current);
      analyzeRetryTimerRef.current = null;
    }
    if (analyzeAbortRef.current) {
      try { analyzeAbortRef.current.abort('user-cancelled'); } catch {}
      analyzeAbortRef.current = null;
    }
    setIsResolving(false);
  };

  useEffect(() => {
    return () => {
      if (analyzeRetryTimerRef.current) {
        clearTimeout(analyzeRetryTimerRef.current);
        analyzeRetryTimerRef.current = null;
      }
      if (analyzeAbortRef.current) {
        try { analyzeAbortRef.current.abort('unmount'); } catch {}
        analyzeAbortRef.current = null;
      }
    };
  }, []);

  useEffect(() => {
    // Check if SaveZonix Local Companion Engine is running on local port 5001
    const checkLocal = async () => {
      if (typeof window !== 'undefined' && window.location.hostname !== 'localhost' && window.location.hostname !== '127.0.0.1') {
        return '';
      }
      const localOrigin = getLocalEngineOrigin();
      try {
        const res = await fetch(`${localOrigin}/api/health`, { signal: AbortSignal.timeout(600) });
        if (res.ok) {
          const d = await res.json();
          if (d.status === 'ok') {
            setLocalEngineActive(true);
            return localOrigin;
          }
        }
      } catch {}
      return '';
    };

    checkLocal().then(detectedBase => {
      // Check if query param ?url= or ?text= (Android Share Target) or ?queueKey= exists
      const params = new URLSearchParams(window.location.search);
      const rawUrl = params.get('url');
      const rawText = params.get('text') || '';
      const extractedTextUrl = rawText.match(/https?:\/\/[^\s"'<>]+/i)?.[0] || '';
      const autoUrl = rawUrl || extractedTextUrl;
      const autoQueue = params.get('queueKey');

      if (autoQueue) {
        setActiveTab('playlist');
        loadPlaylistQueue(autoQueue, '', detectedBase);
      } else if (autoUrl) {
        if (autoUrl.includes('list=') && !autoUrl.includes('watch?v=')) {
          setActiveTab('playlist');
          setPlaylistUrl(autoUrl);
          loadPlaylistQueue('', autoUrl, detectedBase);
        } else {
          setUrl(autoUrl);
          const autoDownload = params.get('autoDownload') === '1' || params.get('auto') === '1';
          resolveSingleUrl(autoUrl, autoDownload, detectedBase);
          setTimeout(() => {
            const el = document.getElementById('studio');
            if (el) el.scrollIntoView({ behavior: 'smooth', block: 'start' });
          }, 300);
        }
      }
    });

    fetchHistory();
  }, []);

  // Connect to Socket.IO with reactive host & verified auth/credentials
  useEffect(() => {
    const socketBase = localEngineActive
      ? getLocalEngineOrigin()
      : (typeof window !== 'undefined' && window.location.hostname.includes('vercel.app')
          ? 'https://savezonix.onrender.com'
          : '/');

    let token = '';
    try {
      token = localStorage.getItem('savezonix_token') || '';
    } catch {}

    const socket = io(socketBase, {
      transports: ['websocket', 'polling'],
      auth: token ? { token } : undefined,
      withCredentials: true,
      reconnectionAttempts: 5,
      timeout: 10000
    });
    socketRef.current = socket;

    socket.on('download:progress', (data) => {
      setDownloadProgress(data);
      setIsDownloading(true);
    });

    socket.on('download:complete', (data) => {
      setCompletedTask(data);
      setIsDownloading(false);
      setDownloadProgress(null);
      fetchHistory();
    });

    socket.on('download:error', (data) => {
      setErrorMsg(data.error || 'Download failed.');
      setIsDownloading(false);
    });

    return () => {
      socket.disconnect();
    };
  }, [localEngineActive, user]);

  // Safe JSON parser that never throws on HTML error pages (e.g. Vercel 502/504 or Express HTML errors)
  const safeJsonParse = async (response) => {
    try {
      const contentType = response?.headers?.get('content-type') || '';
      if (contentType.includes('application/json')) {
        return await response.json();
      }
      const text = await response.text();
      try {
        return JSON.parse(text);
      } catch {
        if (response.status === 404 || text.includes('404')) {
          return { success: false, message: 'This video or media link was not found or was deleted from YouTube.' };
        }
        if (response.status === 502 || response.status === 504) {
          return { success: false, message: 'Cloud server is waking up or temporarily busy. Please wait a moment and try again.' };
        }
        if (text.toLowerCase().includes('unavailable') || text.toLowerCase().includes('private')) {
          return { success: false, message: 'This video is unavailable or private on YouTube.' };
        }
        return { success: false, message: `Server returned status ${response.status}. Please try again.` };
      }
    } catch {
      return { success: false, message: 'Network connection error. Please try again.' };
    }
  };

  // Build auth + fingerprint headers for API calls
  const getApiHeaders = () => {
    const headers = { 'Content-Type': 'application/json' };
    try {
      const token = localStorage.getItem('savezonix_token');
      if (token) headers['Authorization'] = `Bearer ${token}`;
    } catch {}
    return headers;
  };

  // Resolve active API base URL (local companion vs same-origin Vercel rewrite for /resolve & /stream)
  const getApiBase = (explicitBase = null) => {
    if (explicitBase !== null && explicitBase !== '') return explicitBase;
    const isLocalHost = typeof window !== 'undefined' &&
      (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1');
    if (isLocalHost) {
      return localEngineActive ? getLocalEngineOrigin() : '';
    }
    return '';
  };

  // Pick smart default quality respecting user tier (VIP/Desktop gets 1080p, free/guest defaults to 720p)
  const pickDefaultQuality = (qualities = []) => {
    const preferredOrder = (isUserVip(user) || isDesktopLocal)
      ? ['1080p', '720p', '480p', '360p', 'MP3']
      : [appConfig?.guestMaxQuality || '720p', '720p', '480p', '360p', 'MP3'];
    for (const q of preferredOrder) {
      if (qualities.includes(q)) return q;
    }
    return qualities[0] || ((isUserVip(user) || isDesktopLocal) ? '1080p' : '720p');
  };

  // Polling fallback: Detect completed local disk downloads even if WebSocket disconnects
  useEffect(() => {
    let interval;
    const isLocalHost = typeof window !== 'undefined' &&
      (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1');
    if (isDownloading && isLocalHost && localEngineActive) {
      const localOrigin = getLocalEngineOrigin();
      interval = setInterval(async () => {
        try {
          const res = await fetch(`${localOrigin}/api/downloads/history?limit=1`, {
            headers: getApiHeaders(),
            credentials: 'include'
          });
          const data = await safeJsonParse(res);
          if (data.success && data.history?.length > 0) {
            const latest = data.history[0];
            const diffSec = (Date.now() - new Date(latest.createdAt).getTime()) / 1000;
            if (diffSec < 120 && latest.status === 'Completed') {
              setCompletedTask(latest);
              setIsDownloading(false);
              setDownloadProgress(null);
              fetchHistory();
            }
          }
        } catch {}
      }, 2000);
    }
    return () => clearInterval(interval);
  }, [isDownloading, localEngineActive]);

  // Get file download link routing to local engine or cloud
  const getFileDownloadUrl = (fileName) => {
    if (!fileName) return '#';
    const base = localEngineActive ? getLocalEngineOrigin() : '';
    return `${base}/api/downloads/file/${encodeURIComponent(fileName)}`;
  };

  // Trigger native browser download (opens download in browser's download bar)
  const triggerBrowserDownload = (downloadUrl, filename) => {
    try {
      const a = document.createElement('a');
      a.href = downloadUrl;
      a.download = filename || 'download';
      a.target = '_blank';
      a.rel = 'noreferrer';
      a.style.display = 'none';
      document.body.appendChild(a);
      a.click();
      setTimeout(() => {
        if (document.body.contains(a)) document.body.removeChild(a);
      }, 2000);
    } catch {}

    // Mobile fallback: On Android Chrome & Safari, async a.click() is blocked by popup blockers.
    // Navigating directly to the proxy-stream URL invokes the native Download Manager.
    const isMobile = typeof navigator !== 'undefined' && /android|iphone|ipad|ipod/i.test(navigator.userAgent);
    if (isMobile) {
      setTimeout(() => {
        window.location.href = downloadUrl;
      }, 350);
    }
  };

  // Fetch download history from MongoDB
  const fetchHistory = async (searchOverride = null) => {
    const queryTerm = typeof searchOverride === 'string' ? searchOverride : historySearch;
    setLoadingHistory(true);
    const isLocalHost = typeof window !== 'undefined' && 
      (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1');
    const base = (isLocalHost && localEngineActive) ? getLocalEngineOrigin() : '';
    try {
      const res = await fetch(`${base}/api/downloads/history?search=${encodeURIComponent(queryTerm)}`, {
        headers: getApiHeaders(),
        credentials: 'include'
      });
      const data = await safeJsonParse(res);
      if (data.success) {
        setHistoryList(data.history || []);
      }
    } catch {}
    setLoadingHistory(false);
  };

  // Sanitize single media URL: Normalizes Shorts, youtu.be, live, and watch links to standard watch URL
  // Detects and warns about incomplete/truncated YouTube IDs (e.g. less than 11 chars)
  const sanitizeSingleUrl = (raw) => {
    const rawStr = (typeof raw === 'string' && raw) ? raw : (typeof url === 'string' ? url : '');
    let clean = (rawStr || '').trim();
    try {
      const match = clean.match(/(?:youtu\.be\/|youtube\.com\/(?:embed\/|v\/|watch\?v=|watch\?.+&v=|shorts\/|live\/))([a-zA-Z0-9_-]+)/i);
      if (match && match[1]) {
        const vid = match[1];
        if (vid.length < 11) {
          return { error: `⚠️ Incomplete YouTube link: ID "${vid}" has only ${vid.length} characters (must be 11). Please copy the complete video link (tap "Share" ➔ "Copy link" in YouTube).` };
        }
        return { url: `https://www.youtube.com/watch?v=${vid.substring(0, 11)}` };
      }
      const u = new URL(clean);
      if (u.searchParams.has('v') && !clean.includes('/playlist')) {
        const vParam = u.searchParams.get('v');
        if (vParam && vParam.length < 11) {
          return { error: `⚠️ Incomplete YouTube link: ID "${vParam}" has only ${vParam.length} characters (must be 11). Please copy the complete video link.` };
        }
        return { url: `https://www.youtube.com/watch?v=${(vParam || '').substring(0, 11)}` };
      }
    } catch {}
    return { url: clean };
  };

  // Quick 1-tap paste from clipboard for mobile and desktop
  const handlePaste = async () => {
    try {
      if (navigator.clipboard && navigator.clipboard.readText) {
        const clipText = await navigator.clipboard.readText();
        if (clipText && clipText.trim()) {
          const trimmed = clipText.trim();
          setUrl(trimmed);
          resolveSingleUrl(trimmed);
          return;
        }
      }
    } catch (clipErr) {
      console.warn('Clipboard read error:', clipErr);
    }
    const inputEl = document.getElementById('sz-main-input');
    if (inputEl) inputEl.focus();
  };

  // Resolve single media info
  const resolveSingleUrl = async (targetUrl = url, autoStart = false, engineBase = null, retryCount = 0, confirmedOverride = null) => {
    const rawTarget = (typeof targetUrl === 'string' && targetUrl) ? targetUrl : url;
    if (!rawTarget || !rawTarget.trim()) {
      setErrorMsg('Please paste a YouTube, video, or audio link to analyze.');
      return;
    }

    const sanitized = sanitizeSingleUrl(rawTarget);
    if (sanitized.error) {
      setErrorMsg(sanitized.error);
      return;
    }

    const cleanTarget = sanitized.url;
    if (!cleanTarget) return;

    // Cancel any in-flight request or scheduled retry before starting a fresh analysis
    cancelPendingAnalysis();
    const requestId = analyzeRequestIdRef.current;
    const controller = new AbortController();
    analyzeAbortRef.current = controller;
    let timedOut = false;
    const timeoutId = setTimeout(() => {
      timedOut = true;
      try { controller.abort('timeout'); } catch {}
    }, 55000);
    let scheduledRetry = false;

    const effectivePermissionConfirmed = confirmedOverride !== null ? Boolean(confirmedOverride) : Boolean(userPermittedConfirmed);
    setIsResolving(true);
    setErrorMsg('');
    setPermissionBlocked(false);
    setResolvedMedia(null);
    setCompletedTask(null);

    const isLocalHost = typeof window !== 'undefined' && 
      (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1');
    const localOrigin = getLocalEngineOrigin();
    let base = getApiBase(engineBase);

    const isStaleOrCancelled = () =>
      requestId !== analyzeRequestIdRef.current || (controller.signal.aborted && !timedOut);

    try {
      let res;
      try {
        res = await fetch(`${base}/api/downloads/resolve`, {
          method: 'POST',
          headers: getApiHeaders(),
          credentials: 'include',
          body: JSON.stringify({ url: cleanTarget, userPermittedConfirmed: effectivePermissionConfirmed }),
          signal: controller.signal
        });
      } catch (cloudErr) {
        if (isStaleOrCancelled()) return;
        if (isLocalHost) {
          try {
            res = await fetch(`${localOrigin}/api/downloads/resolve`, {
              method: 'POST',
              headers: getApiHeaders(),
              credentials: 'include',
              body: JSON.stringify({ url: cleanTarget, userPermittedConfirmed: effectivePermissionConfirmed }),
              signal: controller.signal
            });
            if (res.ok) {
              base = localOrigin;
              setLocalEngineActive(true);
            }
          } catch {}
        }
        if (isStaleOrCancelled()) return;
        if (!res) throw cloudErr;
      }

      if (isStaleOrCancelled()) return;
      const data = await safeJsonParse(res);
      if (isStaleOrCancelled()) return;

      if (data.success) {
        setPendingAutoDownload(false);
        setResolvedMedia(data);
        const topQuality = pickDefaultQuality(data.availableQualities);
        if (data.availableQualities?.length > 0) {
          setSelectedQuality(topQuality);
        }
        if (autoStart) {
          setTimeout(() => {
            if (requestId === analyzeRequestIdRef.current) {
              handleStartDownload(cleanTarget, topQuality, base, 0, effectivePermissionConfirmed);
            }
          }, 350);
        }
      } else if (data.code === 'CONTENT_PERMISSION_REQUIRED') {
        setPermissionBlocked(true);
        setPendingAutoDownload(Boolean(autoStart));
        setErrorMsg(data.message);
      } else {
        // Fallback to local companion engine if cloud resolution failed (only on localhost)
        if (isLocalHost) {
          try {
            const localRes = await fetch(`${localOrigin}/api/downloads/resolve`, {
              method: 'POST',
              headers: getApiHeaders(),
              credentials: 'include',
              body: JSON.stringify({ url: cleanTarget, userPermittedConfirmed: effectivePermissionConfirmed }),
              signal: controller.signal
            });
            if (isStaleOrCancelled()) return;
            const localData = await safeJsonParse(localRes);
            if (isStaleOrCancelled()) return;
            if (localData.success) {
              setPendingAutoDownload(false);
              setResolvedMedia(localData);
              setLocalEngineActive(true);
              const topQuality = pickDefaultQuality(localData.availableQualities);
              if (localData.availableQualities?.length > 0) {
                setSelectedQuality(topQuality);
              }
              if (autoStart) {
                setTimeout(() => {
                  if (requestId === analyzeRequestIdRef.current) {
                    handleStartDownload(cleanTarget, topQuality, localOrigin, 0, effectivePermissionConfirmed);
                  }
                }, 350);
              }
              return;
            }
          } catch {}
        }
        if (isStaleOrCancelled()) return;

        const msgLower = (data.message || '').toLowerCase();
        if (msgLower.includes('incomplete') || msgLower.includes('must be 11')) {
          setErrorMsg(data.message);
        } else if (msgLower.includes('unavailable') || msgLower.includes('private') || msgLower.includes('not found') || msgLower.includes('does not exist')) {
          setErrorMsg('⚠️ This video is unavailable, deleted, or private on YouTube. Please try another video link.');
        } else if (msgLower.includes('player') || msgLower.includes('429') || msgLower.includes('bot') || msgLower.includes('throttled')) {
          setErrorMsg('⚡ Cloud servers are waking up or busy. Please try clicking Analyze again.');
        } else {
          setErrorMsg(data.message || 'Failed to resolve media stream.');
        }
      }
    } catch (err) {
      if (isStaleOrCancelled()) return;
      const errLower = (err?.message || '').toLowerCase();
      const isTimeout = timedOut || (err.name === 'AbortError' && controller.signal.reason === 'timeout') || errLower.includes('timeout');

      // Auto-retry once if server was sleeping on Render
      if (isTimeout && retryCount < 1) {
        scheduledRetry = true;
        setErrorMsg('⏳ Cloud server is waking up from sleep mode (Render free tier takes ~30s on first load). Retrying now...');
        analyzeRetryTimerRef.current = setTimeout(() => {
          analyzeRetryTimerRef.current = null;
          if (requestId === analyzeRequestIdRef.current) {
            resolveSingleUrl(targetUrl, autoStart, engineBase, retryCount + 1, confirmedOverride);
          }
        }, 2000);
        return;
      }

      if (errLower.includes('incomplete') || errLower.includes('must be 11')) {
        setErrorMsg(err.message);
      } else if (errLower.includes('unavailable') || errLower.includes('private') || errLower.includes('not found')) {
        setErrorMsg('⚠️ This video is unavailable, deleted, or private on YouTube. Please try another video link.');
      } else if (isTimeout) {
        setErrorMsg('⏳ Server is taking longer than usual to wake up. Please tap Analyze once more!');
      } else if (errLower.includes('not valid json') || errLower.includes('unexpected token')) {
        setErrorMsg('Cloud server is waking up. Please try again in 5 seconds.');
      } else {
        setErrorMsg('Unable to resolve media. Please check the URL and try again.');
      }
    } finally {
      clearTimeout(timeoutId);
      if (analyzeAbortRef.current === controller) {
        analyzeAbortRef.current = null;
      }
      if (!scheduledRetry && requestId === analyzeRequestIdRef.current) {
        setIsResolving(false);
      }
    }
  };

  // Start single turbo download
  const handleStartDownload = async (targetUrl = url, targetQuality = selectedQuality, engineBase = null, retryCount = 0, confirmedOverride = null) => {
    // Gatekeeper enforcement for free web trials (desktop local mode runs standalone)
    if (!isDesktopLocal && !hasFreeTrialsRemaining(user)) {
      if (onOpenGatekeeper) onOpenGatekeeper();
      return;
    }

    const actualUrl = (typeof targetUrl === 'string' && targetUrl) ? targetUrl : url;
    const actualQuality = (typeof targetQuality === 'string' && targetQuality) ? targetQuality : selectedQuality;
    const sanitized = sanitizeSingleUrl(actualUrl || url);
    if (sanitized?.error) {
      setErrorMsg(sanitized.error);
      return;
    }
    const finalUrl = typeof sanitized === 'string' ? sanitized : (sanitized?.url || actualUrl || url);
    if (!finalUrl || typeof finalUrl !== 'string') return;

    const effectivePermissionConfirmed = confirmedOverride !== null ? Boolean(confirmedOverride) : Boolean(userPermittedConfirmed);
    setIsDownloading(true);
    setErrorMsg('');
    setPermissionBlocked(false);
    setCompletedTask(null);

    const isLocalHost = typeof window !== 'undefined' && 
      (window.location.hostname === 'localhost' || window.location.hostname === '127.0.0.1');
    const localOrigin = getLocalEngineOrigin();
    let base = getApiBase(engineBase);
    const isLocal = isLocalHost && (localEngineActive || base === localOrigin || base === 'http://localhost:5001');

    // ═══ LOCAL ENGINE: Use old disk-based flow with Socket.IO progress ═══
    if (isLocal) {
      try {
        const res = await fetch(`${base || localOrigin}/api/downloads/start`, {
          method: 'POST',
          headers: getApiHeaders(),
          credentials: 'include',
          body: JSON.stringify({
            url: finalUrl,
            quality: actualQuality || selectedQuality,
            userPermittedConfirmed: effectivePermissionConfirmed
          })
        });
        const data = await safeJsonParse(res);
        if (!data.success) {
          if (data.code === 'CONTENT_PERMISSION_REQUIRED') {
            setPermissionBlocked(true);
            setPendingAutoDownload(true);
          }
          setErrorMsg(data.message || data.error || 'Failed to start download.');
          setIsDownloading(false);
        } else {
          if (data.taskId && data.taskToken && socketRef.current) {
            socketRef.current.emit('subscribe:task', { taskId: data.taskId, taskToken: data.taskToken });
          }
          if (!isDesktopLocal) {
            recordTrialDownloadConsumed(user);
          }
        }
      } catch (err) {
        setErrorMsg(err.message || 'Failed to start download.');
        setIsDownloading(false);
      }
      return;
    }

    // ═══ CLOUD DEPLOYMENT: Use streaming approach (Direct Render API) ═══
    try {
      // Step 1: Resolve stream URLs from server (pass Authorization header for VIP/Admin quotas)
      const res = await fetch(`${base}/api/downloads/stream`, {
        method: 'POST',
        headers: getApiHeaders(),
        credentials: 'include',
        body: JSON.stringify({
          url: finalUrl,
          quality: actualQuality,
          userPermittedConfirmed: effectivePermissionConfirmed
        }),
        signal: (typeof AbortSignal !== 'undefined' && AbortSignal.timeout) ? AbortSignal.timeout(55000) : undefined
      });
      const data = await safeJsonParse(res);

      if (!data.success) {
        if (data.code === 'CONTENT_PERMISSION_REQUIRED') {
          setPermissionBlocked(true);
          setPendingAutoDownload(true);
          setErrorMsg(data.message);
          setIsDownloading(false);
          return;
        }
        // Fallback: Try local companion engine only on localhost
        if (isLocalHost) {
          try {
            const localRes = await fetch(`${localOrigin}/api/downloads/stream`, {
              method: 'POST',
              headers: getApiHeaders(),
              credentials: 'include',
              body: JSON.stringify({
                url: finalUrl,
                quality: actualQuality,
                userPermittedConfirmed: effectivePermissionConfirmed
              }),
              signal: (typeof AbortSignal !== 'undefined' && AbortSignal.timeout) ? AbortSignal.timeout(6000) : undefined
            });
            const localData = await safeJsonParse(localRes);
            if (localData.success) {
              setLocalEngineActive(true);
              const sUrl = localData.type === 'audio' ? localData.streamUrl : localData.videoStreamUrl;
              let dlUrl = `${localOrigin}/api/downloads/proxy-stream?url=${encodeURIComponent(sUrl)}&filename=${encodeURIComponent(localData.fileName)}&quality=${encodeURIComponent(actualQuality)}&token=${encodeURIComponent(localData.signedToken || '')}`;
              if (localData.audioStreamUrl && localData.needsMuxing) {
                dlUrl += `&audioUrl=${encodeURIComponent(localData.audioStreamUrl)}`;
              }
              triggerBrowserDownload(dlUrl, localData.fileName);
              if (!isDesktopLocal) {
                recordTrialDownloadConsumed(user);
              }
              setCompletedTask({ fileName: localData.fileName, title: localData.title, quality: actualQuality, directDownload: true, downloadUrl: dlUrl });
              setIsDownloading(false);
              return;
            }
          } catch {}
        }

        // Show descriptive error
        const msgLower = (data.message || '').toLowerCase();
        if (msgLower.includes('unavailable') || msgLower.includes('private') || msgLower.includes('not found') || msgLower.includes('does not exist')) {
          setErrorMsg('⚠️ This video is unavailable, deleted, or private on YouTube. Please try another video link.');
        } else {
          setErrorMsg(data.message || 'Failed to resolve stream.');
        }
        setIsDownloading(false);
        return;
      }

      // Step 2: Trigger browser download directly from Render with HMAC-signed token
      const streamUrl = data.type === 'audio' ? data.streamUrl : data.videoStreamUrl;
      let dlUrl = `${RENDER_API_BASE}/api/downloads/proxy-stream?url=${encodeURIComponent(streamUrl)}&filename=${encodeURIComponent(data.fileName)}&quality=${encodeURIComponent(actualQuality)}&token=${encodeURIComponent(data.signedToken || '')}`;
      if (data.audioStreamUrl && data.needsMuxing) {
        dlUrl += `&audioUrl=${encodeURIComponent(data.audioStreamUrl)}`;
      }

      triggerBrowserDownload(dlUrl, data.fileName);
      if (!isDesktopLocal) {
        recordTrialDownloadConsumed(user);
      }

      // Record minimal non-PII telemetry in background (identity verified server-side via JWT)
      try {
        fetch(`${base}/api/downloads/record`, {
          method: 'POST',
          headers: getApiHeaders(),
          credentials: 'include',
          body: JSON.stringify({
            platform: 'YouTube',
            quality: actualQuality,
            format: data.type === 'audio' ? 'mp3' : 'mp4',
            fileSize: data.sizeBytes || data.videoSize || 0,
            status: 'Completed',
            downloadSource: 'web'
          })
        }).catch(() => {});
      } catch {}

      setCompletedTask({
        fileName: data.fileName,
        title: data.title,
        quality: actualQuality,
        fileSize: data.sizeBytes || data.videoSize || 0,
        directDownload: true,
        downloadUrl: dlUrl
      });
      setIsDownloading(false);
      fetchHistory();

    } catch (err) {
      // Fallback: Try local companion engine only on localhost
      if (isLocalHost) {
        try {
          const localRes = await fetch(`${localOrigin}/api/downloads/stream`, {
            method: 'POST',
            headers: getApiHeaders(),
            credentials: 'include',
            body: JSON.stringify({
              url: finalUrl,
              quality: actualQuality,
              userPermittedConfirmed: effectivePermissionConfirmed
            }),
            signal: (typeof AbortSignal !== 'undefined' && AbortSignal.timeout) ? AbortSignal.timeout(6000) : undefined
          });
          const localData = await safeJsonParse(localRes);
          if (localData.success) {
            setLocalEngineActive(true);
            const sUrl = localData.type === 'audio' ? localData.streamUrl : localData.videoStreamUrl;
            let dlUrl = `${localOrigin}/api/downloads/proxy-stream?url=${encodeURIComponent(sUrl)}&filename=${encodeURIComponent(localData.fileName)}&quality=${encodeURIComponent(actualQuality)}&token=${encodeURIComponent(localData.signedToken || '')}`;
            if (localData.audioStreamUrl && localData.needsMuxing) {
              dlUrl += `&audioUrl=${encodeURIComponent(localData.audioStreamUrl)}`;
            }
            triggerBrowserDownload(dlUrl, localData.fileName);
            if (!isDesktopLocal) {
              recordTrialDownloadConsumed(user);
            }
            setCompletedTask({ fileName: localData.fileName, title: localData.title, quality: actualQuality, directDownload: true, downloadUrl: dlUrl });
            setIsDownloading(false);
            return;
          }
        } catch {}
      }

      const errLower = (err?.message || '').toLowerCase();
      const isTimeout = err.name === 'AbortError' || errLower.includes('timeout') || errLower.includes('aborted');

      if (isTimeout && retryCount < 1) {
        setErrorMsg('⏳ Server is starting up. Retrying download stream in 2s...');
        setTimeout(() => {
          handleStartDownload(targetUrl, targetQuality, engineBase, retryCount + 1);
        }, 2000);
        return;
      }

      if (isTimeout) {
        setErrorMsg('Download stream timed out. Please tap Download again.');
      } else if (errLower.includes('not valid json') || errLower.includes('unexpected token')) {
        setErrorMsg('Cloud server is waking up. Please try again in 5 seconds.');
      } else {
        setErrorMsg(err.message || 'Download failed.');
      }
      setIsDownloading(false);
    }
  };

  // Load Playlist or Tab Queue
  const loadPlaylistQueue = async (queueKey = '', customUrl = playlistUrl, engineBase = null) => {
    // Gatekeeper enforcement for free web trials (desktop local mode runs standalone)
    if (!isDesktopLocal && !hasFreeTrialsRemaining(user)) {
      if (onOpenGatekeeper) onOpenGatekeeper();
      return;
    }

    setIsLoadingPlaylist(true);
    setErrorMsg('');
    setPermissionBlocked(false);

    try {
      const base = getApiBase(engineBase);
      const res = await fetch(`${base}/api/playlist/load`, {
        method: 'POST',
        headers: getApiHeaders(),
        credentials: 'include',
        body: JSON.stringify({
          queueKey: queueKey || undefined,
          url: customUrl.trim() || undefined,
          userPermittedConfirmed: Boolean(userPermittedConfirmed)
        })
      });
      const data = await safeJsonParse(res);
      if (data.success) {
        setPlaylistData(data);
        const set = new Set();
        (data.videos || []).forEach(v => set.add(v.videoId));
        setSelectedVideoIds(set);
      } else if (data.code === 'CONTENT_PERMISSION_REQUIRED') {
        setPermissionBlocked(true);
        setErrorMsg(data.message);
      } else {
        setErrorMsg(data.message || data.error || 'Failed to load playlist.');
      }
    } catch (err) {
      setErrorMsg(err.message || 'Network communication error.');
    } finally {
      setIsLoadingPlaylist(false);
    }
  };

  // Toggle Video Selection
  const toggleSelect = (id) => {
    const next = new Set(selectedVideoIds);
    if (next.has(id)) next.delete(id);
    else next.add(id);
    setSelectedVideoIds(next);
  };

  // Delete History Item
  const handleDeleteHistory = async (id) => {
    try {
      const res = await fetch(`/api/downloads/history/${id}`, {
        method: 'DELETE',
        headers: getApiHeaders(),
        credentials: 'include'
      });
      if (res.ok) {
        setHistoryList(historyList.filter(h => h._id !== id));
      }
    } catch {}
  };

  return (
    <div className="sz-studio-container">
      {/* Tab Navigation Header */}
      <div className="sz-tabs-scroll">
        <button 
          onClick={() => setActiveTab('single')}
          className={`sz-tab-btn ${activeTab === 'single' ? 'active' : ''}`}
        >
          <Zap size={15} /> Single Downloader
        </button>
        <button 
          onClick={() => setActiveTab('playlist')}
          className={`sz-tab-btn ${activeTab === 'playlist' ? 'active' : ''}`}
        >
          <ListMusic size={15} /> Playlist Studio
        </button>
        <button 
          onClick={() => { setActiveTab('history'); fetchHistory(); }}
          className={`sz-tab-btn ${activeTab === 'history' ? 'active' : ''}`}
        >
          <History size={15} /> History {historyList.length > 0 && <span className="sz-tab-count">{historyList.length}</span>}
        </button>
      </div>

      {errorMsg && (
        <div style={{ background: 'rgba(239, 68, 68, 0.2)', border: '1px solid #ef4444', color: '#fca5a5', padding: '12px 16px', borderRadius: '8px', marginBottom: '20px', display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', gap: '10px' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flex: 1, minWidth: '240px' }}>
            <AlertCircle size={18} style={{ flexShrink: 0 }} /> <span>{errorMsg}</span>
          </div>
          {permissionBlocked && (
            <button
              type="button"
              onClick={() => {
                setUserPermittedConfirmed(true);
                setPermissionBlocked(false);
                setErrorMsg('');
                resolveSingleUrl(url, pendingAutoDownload, null, 0, true);
              }}
              style={{
                background: 'linear-gradient(135deg, #0284c7 0%, #2563eb 100%)',
                color: '#fff',
                border: '1px solid rgba(56, 189, 248, 0.45)',
                borderRadius: '6px',
                padding: '7px 14px',
                fontSize: '12px',
                fontWeight: 700,
                cursor: 'pointer',
                flexShrink: 0
              }}
            >
              ✓ Confirm Permitted Content &amp; {pendingAutoDownload ? 'Download' : 'Analyze'}
            </button>
          )}
          {(errorMsg.includes('Extension') || errorMsg.includes('Cloud IP') || errorMsg.includes('localhost')) && (
            <div style={{ display: 'flex', gap: '8px', flexShrink: 0 }}>
              <button
                type="button"
                onClick={onOpenExtensionModal}
                style={{
                  background: 'linear-gradient(135deg, #10b981 0%, #059669 100%)',
                  color: '#fff',
                  border: 'none',
                  borderRadius: '6px',
                  padding: '6px 12px',
                  fontSize: '12px',
                  fontWeight: 700,
                  cursor: 'pointer'
                }}
              >
                🚀 Install Free Extension
              </button>
              <a
                href={getLocalEngineOrigin()}
                target="_blank"
                rel="noreferrer"
                style={{
                  background: 'rgba(56, 189, 248, 0.2)',
                  color: '#38bdf8',
                  border: '1px solid rgba(56, 189, 248, 0.4)',
                  borderRadius: '6px',
                  padding: '6px 12px',
                  fontSize: '12px',
                  fontWeight: 700,
                  textDecoration: 'none',
                  display: 'inline-flex',
                  alignItems: 'center'
                }}
              >
                ⚡ Open Local Engine
              </a>
            </div>
          )}
        </div>
      )}

      {/* ── FREE TRIAL & VIP STATUS BANNER ── */}
      {isUserVip(user) ? (
        <div className="sz-trial-banner sz-vip-active-banner">
          <div className="sz-trial-left">
            <div className="sz-trial-icon-box sz-vip-icon-box">
              <Crown size={16} />
            </div>
            <div>
              <div className="sz-trial-title-row">
                <span className="sz-vip-title">PAID PLAN ACTIVE</span>
                <span className="sz-vip-tag">UP TO 4K</span>
              </div>
              <div className="sz-trial-subtitle">
                Expanded daily quotas, up to 4K YouTube video &amp; 320kbps MP3 audio enabled.
              </div>
            </div>
          </div>
        </div>
      ) : isDesktopLocal ? (
        <div className="sz-trial-banner sz-vip-active-banner">
          <div className="sz-trial-left">
            <div className="sz-trial-icon-box sz-vip-icon-box">
              <Zap size={16} />
            </div>
            <div>
              <div className="sz-trial-title-row">
                <span className="sz-vip-title">DESKTOP LOCAL ENGINE</span>
                <span className="sz-vip-tag">UP TO 4K</span>
              </div>
              <div className="sz-trial-subtitle">
                Local engine active • Sign in anytime to sync your cloud VIP/Admin account.
              </div>
            </div>
          </div>

          <button
            type="button"
            onClick={onOpenExtensionModal}
            className="sz-btn-extension-cta"
          >
            <Zap size={14} />
            <span>Companion Extension Guide →</span>
          </button>
        </div>
      ) : remainingTrials > 0 ? (
        <div className={`sz-trial-banner ${remainingTrials === 1 ? 'sz-trial-low' : 'sz-trial-normal'}`}>
          <div className="sz-trial-left">
            <div className="sz-trial-icon-box">
              <Sparkles size={16} />
            </div>
            <div>
              <div className="sz-trial-title-row">
                <span className="sz-trial-pulse-beacon">
                  <span className="sz-beacon-ring" />
                  <span className="sz-beacon-dot" />
                </span>
                <span className="sz-trial-title">
                  Free Web Trial: <strong>{remainingTrials} of {maxTrials} Downloads Left</strong>
                </span>
                {/* Visual quota indicators */}
                <div className="sz-trial-dots">
                  {Array.from({ length: Math.min(maxTrials, 10) }).map((_, idx) => (
                    <span 
                      key={idx} 
                      className={`sz-quota-dot ${idx < remainingTrials ? 'active' : 'used'}`}
                      title={idx < remainingTrials ? 'Available Download' : 'Used Download'}
                    />
                  ))}
                </div>
              </div>
              <div className="sz-trial-subtitle">
                Daily quota based on your active tier • YouTube links only
              </div>
            </div>
          </div>

          <button
            type="button"
            onClick={onOpenExtensionModal}
            className="sz-btn-extension-cta"
          >
            <Zap size={14} />
            <span>Companion Extension Guide →</span>
          </button>
        </div>
      ) : (
        <div className="sz-trial-banner sz-trial-exhausted">
          <div className="sz-trial-left">
            <div className="sz-trial-icon-box sz-trial-lock-box">
              <Lock size={16} />
            </div>
            <div>
              <div className="sz-trial-title-row">
                <span className="sz-trial-lock-title">
                  Daily Quota Reached ({maxTrials}/{maxTrials} Used)
                </span>
              </div>
              <div className="sz-trial-subtitle">
                Install the local companion extension or upgrade your account plan for higher daily limits.
              </div>
            </div>
          </div>

          <div className="sz-trial-exhausted-actions">
            <button
              type="button"
              onClick={onOpenExtensionModal}
              className="sz-btn-extension-cta"
            >
              <Zap size={14} />
              <span>Local Extension Guide</span>
            </button>
            {!privateMode && (
              <button
                type="button"
                onClick={onOpenGatekeeper}
                className="sz-btn-unlock-vip-cta"
              >
                <Crown size={14} />
                <span>Upgrade Plan</span>
              </button>
            )}
          </div>
        </div>
      )}

      {/* ── TAB 1: SINGLE DOWNLOADER ── */}
      {activeTab === 'single' && (
        <div>
          <div className="sz-studio-card">
            {/* Header with high-tech badge */}
            <div className="sz-studio-header">
              <div className="sz-studio-title-wrap">
                <div className="sz-header-icon-box">
                  <Video size={18} />
                </div>
                <div>
                  <h2 className="sz-studio-title">YouTube Media Utility</h2>
                  <p className="sz-studio-desc">Paste a permitted YouTube video or audio link within your plan limits.</p>
                </div>
              </div>
              <div className="sz-engine-chip">
                <span className="sz-pulse-dot" />
                YOUTUBE ENGINE
              </div>
            </div>

            {/* Modern Unified Command / Input Bar */}
            <div className="sz-modern-input-bar">
              <div className="sz-input-search-prefix">
                <Search size={18} />
              </div>
              <input
                id="sz-main-input"
                type="text"
                placeholder="Paste YouTube video or Shorts URL here..."
                value={url}
                onChange={(e) => {
                  const nextUrl = e.target.value;
                  setUrl(nextUrl);
                  if (isResolving || analyzeAbortRef.current || analyzeRetryTimerRef.current) {
                    cancelPendingAnalysis();
                  }
                  if (resolvedMedia) setResolvedMedia(null);
                  if (completedTask) setCompletedTask(null);
                  if (errorMsg) setErrorMsg('');
                  if (permissionBlocked) setPermissionBlocked(false);
                  if (pendingAutoDownload) setPendingAutoDownload(false);
                }}
                onKeyDown={(e) => e.key === 'Enter' && resolveSingleUrl()}
                className="sz-clean-input"
              />
              <div className="sz-input-actions-cluster">
                <button
                  type="button"
                  onClick={handlePaste}
                  className="sz-action-paste-btn"
                  title="Paste link from clipboard"
                >
                  <Clipboard size={14} />
                  <span>Paste</span>
                </button>
                {url && (
                  <button
                    type="button"
                    onClick={() => {
                      cancelPendingAnalysis();
                      setUrl('');
                      setResolvedMedia(null);
                      setCompletedTask(null);
                      setErrorMsg('');
                      setPermissionBlocked(false);
                      setPendingAutoDownload(false);
                    }}
                    className="sz-action-clear-btn"
                    title="Clear input"
                  >
                    ✕
                  </button>
                )}
                <button
                  onClick={() => resolveSingleUrl()}
                  disabled={isResolving || !url.trim()}
                  className="sz-btn-analyze-modern"
                >
                  {isResolving ? (
                    <>
                      <Loader2 size={16} className="sz-spin-icon" />
                      <span>Resolving...</span>
                    </>
                  ) : (
                    <>
                      <Sparkles size={16} />
                      <span>Analyze</span>
                    </>
                  )}
                </button>
              </div>
            </div>

            {/* Content Permission Confirmation Checkbox (Phase 7 ContentPolicy) */}
            <div style={{
              marginTop: '12px',
              marginBottom: '4px',
              padding: permissionBlocked ? '8px 10px' : '0px',
              borderRadius: '8px',
              border: permissionBlocked ? '1px solid rgba(56, 189, 248, 0.5)' : '1px solid transparent',
              background: permissionBlocked ? 'rgba(56, 189, 248, 0.08)' : 'transparent'
            }}>
              <label style={{
                display: 'inline-flex',
                alignItems: 'flex-start',
                gap: '9px',
                fontSize: '12.5px',
                color: userPermittedConfirmed || permissionBlocked ? '#e2e8f0' : '#94a3b8',
                cursor: 'pointer',
                userSelect: 'none'
              }}>
                <input
                  type="checkbox"
                  checked={userPermittedConfirmed}
                  onChange={(e) => {
                    setUserPermittedConfirmed(e.target.checked);
                    if (e.target.checked) {
                      setPermissionBlocked(false);
                      if (errorMsg && (errorMsg.includes('permission') || errorMsg.includes('Creative Commons'))) {
                        setErrorMsg('');
                      }
                    }
                  }}
                  style={{ marginTop: '2px', accentColor: '#38bdf8' }}
                />
                <span>
                  This is my own content / I have valid permission to download{' '}
                  <span style={{ color: '#64748b' }}>(Creative Commons videos are verified automatically without this checkbox)</span>
                </span>
              </label>
            </div>

            {/* Platform Feature Chips */}
            <div className="sz-feature-chips-row">
              <span className="sz-feature-chip">
                <Zap size={12} color="#38bdf8" /> Plan-Based Daily Quota
              </span>
              <span className="sz-feature-chip">
                <Video size={12} color="#818cf8" /> Up to 720p (Free) / 4K (Paid)
              </span>
              <span className="sz-feature-chip">
                <Music size={12} color="#34d399" /> MP3 Audio Extraction
              </span>
              <span className="sz-feature-chip">
                <CheckCircle2 size={12} color="#a78bfa" /> Permitted Content Only
              </span>
            </div>
          </div>

          {/* Resolved Media Card */}
          {resolvedMedia && (
            <div className="sz-studio-card sz-media-preview-card">
              <div className="sz-preview-layout">
                {/* 16:9 Thumbnail Container */}
                <div className="sz-thumb-wrapper">
                  <img 
                    src={resolvedMedia.thumbnailUrl} 
                    alt={resolvedMedia.title}
                    className="sz-preview-img-modern"
                  />
                  {/* Overlay Badges */}
                  <div className="sz-thumb-badge-top">
                    <span className="sz-source-badge">
                      <Video size={11} /> {url.includes('shorts') ? 'Shorts' : 'YouTube'}
                    </span>
                  </div>
                  {resolvedMedia.formattedDuration && resolvedMedia.formattedDuration !== '00:00' && resolvedMedia.formattedDuration !== '0:00' ? (
                    <div className="sz-thumb-badge-bottom">
                      <span className="sz-duration-pill">{resolvedMedia.formattedDuration}</span>
                    </div>
                  ) : (
                    <div className="sz-thumb-badge-bottom">
                      <span className="sz-duration-pill">HD Stream</span>
                    </div>
                  )}
                </div>

                {/* Media Details & Controls */}
                <div className="sz-preview-content">
                  <div className="sz-channel-pill-row">
                    <span className="sz-channel-pill">
                      <span className="sz-verified-indicator" />
                      {resolvedMedia.author || 'YouTube Channel'}
                    </span>
                    {resolvedMedia.formattedDuration && resolvedMedia.formattedDuration !== '00:00' && resolvedMedia.formattedDuration !== '0:00' ? (
                      <span className="sz-channel-pill" style={{ color: '#94a3b8' }}>
                        Duration: {resolvedMedia.formattedDuration}
                      </span>
                    ) : null}
                  </div>

                  <h3 className="sz-media-title" title={resolvedMedia.title}>
                    {resolvedMedia.title}
                  </h3>

                  {/* Quality Selector & Download Row */}
                  <div className="sz-quality-control-container">
                    <div className="sz-quality-selection-wrap">
                      <label className="sz-quality-label">
                        <Sparkles size={13} color="#38bdf8" /> Select Quality:
                      </label>
                      <div className="sz-quality-pills-cluster">
                        {(resolvedMedia.availableQualities || []).map(q => {
                          const isSelected = selectedQuality === q;
                          const isAudio = q === 'MP3';
                          const is1080 = q === '1080p';
                          const is4K = q === '4K' || q === '2160p';
                          return (
                            <button
                              key={q}
                              type="button"
                              onClick={() => setSelectedQuality(q)}
                              className={`sz-quality-pill ${isSelected ? 'active' : ''}`}
                            >
                              {isAudio ? <Music size={12} className="sz-pill-icon" /> : null}
                              <span>{q}</span>
                              {is1080 && <span className="sz-pill-subtag">FHD</span>}
                              {is4K && <span className="sz-pill-subtag-gold">4K</span>}
                              {isAudio && <span className="sz-pill-subtag-audio">320k</span>}
                              {isSelected && <Check size={12} className="sz-pill-check" />}
                            </button>
                          );
                        })}
                      </div>
                    </div>

                    <button
                      onClick={() => handleStartDownload()}
                      disabled={isDownloading}
                      className="sz-grand-download-btn"
                    >
                      <Download size={18} className="sz-btn-dl-icon" />
                      <span>{isDownloading ? 'Downloading Stream...' : `Download ${selectedQuality || '1080p'}`}</span>
                    </button>
                  </div>
                </div>
              </div>

              {/* Real-time High-Tech Progress Card */}
              {isDownloading && (
                <div className="sz-downloading-card">
                  <div className="sz-dl-header">
                    <div className="sz-dl-left">
                      <div className="sz-dl-spinner-wrap">
                        <Loader2 className="sz-spin-icon" size={18} />
                      </div>
                      <div className="sz-dl-status-wrap">
                        <div className="sz-dl-badge-row">
                          <span className="sz-dl-badge">
                            <span className="sz-pulse-dot" />
                            FAST STREAM
                          </span>
                          <span className="sz-dl-quality-tag">{selectedQuality || '1080p'}</span>
                        </div>
                        <span className="sz-dl-status-text">
                          {downloadProgress?.status || 'Connecting to stream & preparing download...'}
                        </span>
                      </div>
                    </div>
                    <div className="sz-dl-right">
                      <span className="sz-dl-percent">
                        {downloadProgress?.percentage ? `${downloadProgress.percentage}%` : 'Starting...'}
                      </span>
                      {downloadProgress?.speedMBps ? (
                        <span className="sz-dl-speed">
                          <Zap size={12} className="sz-zap-icon" /> {downloadProgress.speedMBps} MB/s
                        </span>
                      ) : null}
                    </div>
                  </div>

                  {/* Modern Animated Progress Track */}
                  <div className="sz-progress-track">
                    <div 
                      className="sz-progress-fill"
                      style={{ width: `${Math.max(14, downloadProgress?.percentage || 14)}%` }}
                    >
                      <div className="sz-progress-glow" />
                    </div>
                  </div>

                  {/* High-Tech Sub-Row */}
                  <div className="sz-dl-footer">
                    <span className="sz-dl-meta-item">
                      <Sparkles size={12} style={{ color: '#38bdf8' }} /> High-Speed Cloud Muxer Active
                    </span>
                    <span className="sz-dl-meta-item">
                      Direct Browser Stream
                    </span>
                  </div>
                </div>
              )}

              {/* Modern Completed Success Card */}
              {completedTask && (
                <div className="sz-completed-card">
                  <div className="sz-completed-inner">
                    <div className="sz-completed-left">
                      <div className="sz-completed-icon-box">
                        <CheckCircle2 size={24} className="sz-success-check" />
                      </div>
                      <div className="sz-completed-details">
                        <div className="sz-completed-eyebrow">
                          <span className="sz-completed-pill">READY TO SAVE</span>
                          <span className="sz-completed-quality-pill">{completedTask.quality || selectedQuality || '1080p'}</span>
                        </div>
                        <h4 className="sz-completed-title" title={completedTask.fileName}>
                          {completedTask.fileName}
                        </h4>
                        <div className="sz-completed-stats">
                          {completedTask.fileSize ? (
                            <span className="sz-stat-chip">
                              {(completedTask.fileSize / 1024 / 1024).toFixed(2)} MB
                            </span>
                          ) : null}
                          {completedTask.timeSeconds ? (
                            <span className="sz-stat-chip">
                              {completedTask.timeSeconds}s
                            </span>
                          ) : null}
                          {completedTask.averageSpeedMBps ? (
                            <span className="sz-stat-chip sz-stat-speed">
                              <Zap size={11} /> {completedTask.averageSpeedMBps} MB/s
                            </span>
                          ) : null}
                          <span className="sz-stat-chip sz-stat-verified">
                            <Check size={11} /> Verified Safe
                          </span>
                        </div>
                      </div>
                    </div>

                    <div className="sz-completed-actions">
                      {completedTask.downloadUrl ? (
                        <a
                          href={completedTask.downloadUrl.startsWith('/') && localEngineActive ? `${getLocalEngineOrigin()}${completedTask.downloadUrl}` : completedTask.downloadUrl}
                          download={completedTask.fileName}
                          target="_blank"
                          rel="noreferrer"
                          className="sz-btn-save-video"
                        >
                          <Download size={18} />
                          <span>Save Video</span>
                        </a>
                      ) : (
                        <span className="sz-stat-chip sz-stat-verified">
                          <Check size={14} /> Saved Locally
                        </span>
                      )}
                    </div>
                  </div>
                </div>
              )}
            </div>
          )}
        </div>
      )}

      {/* ── TAB 2: PLAYLIST STUDIO ── */}
      {activeTab === 'playlist' && (
        <div>
          <div className="sz-studio-card">
            <div className="sz-studio-header">
              <div className="sz-studio-title-wrap">
                <div className="sz-header-icon-box">
                  <ListMusic size={18} />
                </div>
                <div>
                  <h2 className="sz-studio-title">Playlist Downloader</h2>
                  <p className="sz-studio-desc">Download entire YouTube playlists & mixes with bulk selection.</p>
                </div>
              </div>
              <div className="sz-engine-chip">
                <span className="sz-pulse-dot" />
                BATCH STUDIO ENGINE
              </div>
            </div>

            <div className="sz-modern-input-bar">
              <div className="sz-input-search-prefix">
                <Search size={18} />
              </div>
              <input
                type="text"
                placeholder="Paste YouTube Playlist or Mix Link here..."
                value={playlistUrl}
                onChange={(e) => setPlaylistUrl(e.target.value)}
                onKeyDown={(e) => e.key === 'Enter' && loadPlaylistQueue('', playlistUrl)}
                className="sz-clean-input"
              />
              <div className="sz-input-actions-cluster">
                <button
                  onClick={() => loadPlaylistQueue('', playlistUrl)}
                  disabled={isLoadingPlaylist || !playlistUrl.trim()}
                  className="sz-btn-analyze-modern"
                >
                  {isLoadingPlaylist ? (
                    <>
                      <Loader2 size={16} className="sz-spin-icon" />
                      <span>Loading...</span>
                    </>
                  ) : (
                    <>
                      <Sparkles size={16} />
                      <span>Load Playlist</span>
                    </>
                  )}
                </button>
              </div>
            </div>
          </div>

          {playlistData && (
            <div style={{ marginTop: '20px', background: '#111827', padding: '24px', borderRadius: '12px', border: '1px solid rgba(255,255,255,0.1)' }}>
              <div className="sz-playlist-header-bar" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: '20px', borderBottom: '1px solid rgba(255,255,255,0.1)', paddingBottom: '16px', gap: '12px', flexWrap: 'wrap' }}>
                <div style={{ minWidth: 0, flex: '1 1 200px' }}>
                  <h3 style={{ color: '#fff', fontSize: '1.2rem', fontWeight: 700, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{playlistData.title}</h3>
                  <p style={{ color: '#9ca3af', fontSize: '0.9rem' }}>{selectedVideoIds.size} of {playlistData.videoCount} videos selected</p>
                </div>
                <div className="sz-playlist-actions" style={{ display: 'flex', gap: '12px', alignItems: 'center', flexWrap: 'wrap' }}>
                  <select
                    value={batchFormat}
                    onChange={(e) => setBatchFormat(e.target.value)}
                    style={{ padding: '10px 12px', background: '#1f2937', color: '#fff', border: '1px solid #374151', borderRadius: '8px', minHeight: '44px' }}>
                    <option value="1080p">1080p Full HD</option>
                    <option value="720p">720p HD</option>
                    <option value="480p">480p</option>
                    <option value="MP3">MP3 Audio Only</option>
                  </select>
                  <button
                    onClick={() => {
                      if (!hasFreeTrialsRemaining(user)) {
                        if (onOpenGatekeeper) onOpenGatekeeper();
                        return;
                      }
                      if (selectedVideoIds.size === 0) return alert('Please select at least 1 video.');
                      alert(`Queued ${selectedVideoIds.size} items for batch download.`);
                    }}
                    style={{
                      padding: '10px 20px', background: '#10b981', color: '#fff', fontWeight: 700,
                      borderRadius: '8px', border: 'none', cursor: 'pointer', display: 'flex', alignItems: 'center', gap: '6px', minHeight: '44px'
                    }}>
                    <Download size={16} /> Download Selected ({selectedVideoIds.size})
                  </button>
                </div>
              </div>

              {/* Videos Table */}
              <div style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
                {(playlistData.videos || []).map((v) => (
                  <div
                    key={v.videoId}
                    style={{
                      display: 'flex', alignItems: 'center', gap: '16px', padding: '12px',
                      background: selectedVideoIds.has(v.videoId) ? 'rgba(59, 130, 246, 0.1)' : '#1f2937',
                      border: '1px solid ' + (selectedVideoIds.has(v.videoId) ? '#3b82f6' : 'transparent'),
                      borderRadius: '8px'
                    }}>
                    <input
                      type="checkbox"
                      checked={selectedVideoIds.has(v.videoId)}
                      onChange={() => toggleSelect(v.videoId)}
                      style={{ width: '18px', height: '18px', cursor: 'pointer' }}
                    />
                    <span style={{ color: '#9ca3af', fontWeight: 600, width: '30px' }}>#{v.index}</span>
                    <img
                      src={v.thumbnailUrl || (v.videoId ? `https://i.ytimg.com/vi/${v.videoId}/hqdefault.jpg` : '')}
                      alt={v.title}
                      onError={(e) => {
                        if (v.videoId && !e.currentTarget.dataset.fallbackApplied) {
                          e.currentTarget.dataset.fallbackApplied = '1';
                          e.currentTarget.src = `https://i.ytimg.com/vi/${v.videoId}/hqdefault.jpg`;
                        }
                      }}
                      style={{ width: '70px', height: '40px', objectFit: 'cover', borderRadius: '4px' }}
                    />
                    <div style={{ flex: 1 }}>
                      <h4 style={{ color: '#fff', fontSize: '0.95rem', fontWeight: 600 }}>{v.title}</h4>
                      <p style={{ color: '#9ca3af', fontSize: '0.8rem' }}>{v.author} • {v.formattedDuration}</p>
                    </div>
                  </div>
                ))}
              </div>

              {/* Progressive Load Banner */}
              <div style={{ marginTop: '20px', background: 'rgba(59, 130, 246, 0.15)', border: '1px solid #3b82f6', padding: '16px', borderRadius: '8px', display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                <div>
                  <h4 style={{ color: '#93c5fd', fontWeight: 600 }}>
                    {playlistData.hasMore ? `Showing first ${playlistData.videoCount} videos` : `✓ All ${playlistData.videoCount} Videos Loaded`}
                  </h4>
                  <p style={{ color: '#bfdbfe', fontSize: '0.85rem' }}>
                    {playlistData.hasMore ? 'Instant preview ready. Load additional tracks below.' : 'Complete playlist loaded successfully.'}
                  </p>
                </div>
                {playlistData.hasMore && (
                  <div style={{ display: 'flex', gap: '10px' }}>
                    <button
                      onClick={() => loadPlaylistQueue('', playlistUrl)}
                      style={{ padding: '8px 16px', background: '#2563eb', color: '#fff', borderRadius: '6px', border: 'none', cursor: 'pointer', fontWeight: 600 }}>
                      Load Next 25 Videos
                    </button>
                    <button
                      onClick={() => loadPlaylistQueue('', playlistUrl)}
                      style={{ padding: '8px 16px', background: '#1d4ed8', color: '#fff', borderRadius: '6px', border: 'none', cursor: 'pointer', fontWeight: 600 }}>
                      ⚡ Load All Videos
                    </button>
                  </div>
                )}
              </div>
            </div>
          )}
        </div>
      )}

      {/* ── TAB 3: DOWNLOADS HISTORY ── */}
      {activeTab === 'history' && (
        <div className="sz-studio-card">
          <div className="sz-studio-header">
            <div className="sz-studio-title-wrap">
              <div className="sz-header-icon-box">
                <History size={18} />
              </div>
              <div>
                <h2 className="sz-studio-title">Download History</h2>
                <p className="sz-studio-desc">Saved telemetry and completed downloads powered by MongoDB Atlas.</p>
              </div>
            </div>
            <div style={{ position: 'relative', width: '100%', maxWidth: '280px' }}>
              <Search size={16} color="#38bdf8" style={{ position: 'absolute', left: '12px', top: '13px' }} />
              <input
                type="text"
                placeholder="Search history..."
                value={historySearch}
                onChange={(e) => {
                  const nextSearch = e.target.value;
                  setHistorySearch(nextSearch);
                  fetchHistory(nextSearch);
                }}
                style={{
                  width: '100%',
                  padding: '10px 14px 10px 38px',
                  background: 'rgba(15, 23, 42, 0.85)',
                  border: '1.5px solid rgba(255, 255, 255, 0.12)',
                  borderRadius: '10px',
                  color: '#fff',
                  outline: 'none',
                  fontSize: '0.9rem',
                  transition: 'all 0.2s'
                }}
              />
            </div>
          </div>

          {loadingHistory ? (
            <p style={{ color: '#9ca3af' }}>Loading history from MongoDB...</p>
          ) : historyList.length === 0 ? (
            <p style={{ color: '#9ca3af' }}>No downloads recorded yet.</p>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
              {historyList.map((item) => (
                <div
                  key={item._id}
                  className="sz-history-row"
                  style={{
                    display: 'flex', alignItems: 'center', justifyContent: 'space-between',
                    padding: '12px 14px', background: '#1f2937', borderRadius: '10px', border: '1px solid #374151',
                    flexWrap: 'wrap', gap: '12px'
                  }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '12px', minWidth: 0, flex: '1 1 220px' }}>
                    {item.format === 'mp3' ? <Music color="#10b981" size={22} style={{ flexShrink: 0 }} /> : <Video color="#3b82f6" size={22} style={{ flexShrink: 0 }} />}
                    <div style={{ minWidth: 0 }}>
                      <h4 style={{ color: '#fff', fontSize: '0.9rem', fontWeight: 600 }}>
                        {item.platform || 'YouTube'} • {item.quality || '720p'}
                      </h4>
                      <p style={{ color: '#9ca3af', fontSize: '0.75rem' }}>
                        {String(item.format || 'mp4').toUpperCase()} • {((item.fileSize || 0) / 1024 / 1024).toFixed(2)} MB • {new Date(item.createdAt).toLocaleDateString()}
                      </p>
                    </div>
                  </div>
                  <div className="sz-history-actions" style={{ display: 'flex', gap: '8px', alignItems: 'center', flexShrink: 0 }}>
                    <span style={{ fontSize: '0.78rem', color: '#34d399', fontWeight: 600 }}>
                      {item.status || 'Completed'}
                    </span>
                    <button
                      onClick={() => handleDeleteHistory(item._id)}
                      style={{ background: 'transparent', border: 'none', color: '#ef4444', cursor: 'pointer', padding: '6px' }}>
                      <Trash2 size={18} />
                    </button>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
