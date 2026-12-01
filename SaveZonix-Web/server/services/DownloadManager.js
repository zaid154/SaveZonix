const path = require('path');
const fs = require('fs');
const crypto = require('crypto');
const mongoose = require('mongoose');
const turboDownloader = require('./TurboDownloader');
const mediaResolver = require('./MediaResolver');
const ffmpegService = require('./FFmpegService');
const DownloadHistory = require('../models/DownloadHistory');
const { hashIpAddress } = require('../utils/sanitize');
const { validateExternalUrl } = require('../utils/ssrfGuard');
const { signFileDownloadToken } = require('../utils/signedUrls');

class DownloadManager {
    constructor() {
        this.io = null;
        this.downloadsFolder = path.resolve(__dirname, '../../downloads');
        this.mediaFolder = path.join(this.downloadsFolder, 'media');
        if (!fs.existsSync(this.downloadsFolder)) {
            fs.mkdirSync(this.downloadsFolder, { recursive: true });
        }
        if (!fs.existsSync(this.mediaFolder)) {
            fs.mkdirSync(this.mediaFolder, { recursive: true });
        }
        this.cleanupExpiredMediaDirs();
        this._cleanupTimer = setInterval(() => this.cleanupExpiredMediaDirs(), 30 * 60 * 1000);
        if (this._cleanupTimer.unref) this._cleanupTimer.unref();
    }

    stopCleanupTimer() {
        if (this._cleanupTimer) {
            clearInterval(this._cleanupTimer);
            this._cleanupTimer = null;
        }
    }

    _removeTaskDirQuietly(taskId) {
        try {
            const cleanTaskId = String(taskId || '').replace(/[^a-zA-Z0-9_-]/g, '');
            if (!cleanTaskId) return;
            const resolved = path.resolve(this.mediaFolder, cleanTaskId);
            const prefix = this.mediaFolder.endsWith(path.sep) ? this.mediaFolder : this.mediaFolder + path.sep;
            if (resolved.startsWith(prefix) && fs.existsSync(resolved)) {
                fs.rmSync(resolved, { recursive: true, force: true });
            }
        } catch {}
    }

    /**
     * Periodically evicts expired per-task media directories (default 3 hours, past the 2-hour signed link expiry).
     */
    cleanupExpiredMediaDirs(maxAgeMs = 3 * 60 * 60 * 1000) {
        try {
            if (!fs.existsSync(this.mediaFolder)) return;
            const now = Date.now();
            const entries = fs.readdirSync(this.mediaFolder, { withFileTypes: true });
            for (const entry of entries) {
                if (!entry.isDirectory()) continue;
                const fullPath = path.resolve(this.mediaFolder, entry.name);
                const prefix = this.mediaFolder.endsWith(path.sep) ? this.mediaFolder : this.mediaFolder + path.sep;
                if (!fullPath.startsWith(prefix)) continue;
                try {
                    const stats = fs.statSync(fullPath);
                    if ((now - stats.mtimeMs) > maxAgeMs) {
                        fs.rmSync(fullPath, { recursive: true, force: true });
                    }
                } catch {}
            }
        } catch {}
    }

    setSocketIO(io) {
        this.io = io;
    }

    _emitScoped(event, payload, { taskId = '', ownerId = '' } = {}) {
        if (!this.io) return;
        const rooms = [];
        if (taskId) rooms.push(`task:${taskId}`);
        if (ownerId) rooms.push(`user:${ownerId}`);
        if (rooms.length === 0) return;

        let emitter = this.io;
        for (const room of rooms) {
            emitter = emitter.to(room);
        }
        emitter.emit(event, payload);
    }

    emitProgress(report, scope = {}) {
        this._emitScoped('download:progress', report, scope);
    }

    sanitizeFileName(name) {
        if (!name) return 'media_' + Date.now();
        const cleaned = String(name)
            .replace(/\.\./g, '')
            .replace(/[\\/:*?"<>|\x00-\x1f]/g, '')
            .replace(/^\.+/, '')
            .replace(/\s+/g, ' ')
            .trim()
            .substring(0, 150);
        return cleaned || ('media_' + Date.now());
    }

    _resolveTaskDir(taskId) {
        const cleanTaskId = String(taskId || '').replace(/[^a-zA-Z0-9_-]/g, '');
        if (!cleanTaskId) throw new Error('Invalid download task identifier');
        const resolved = path.resolve(this.mediaFolder, cleanTaskId);
        const prefix = this.mediaFolder.endsWith(path.sep) ? this.mediaFolder : this.mediaFolder + path.sep;
        if (!resolved.startsWith(prefix)) {
            throw new Error('Unsafe task directory rejected');
        }
        if (!fs.existsSync(resolved)) {
            fs.mkdirSync(resolved, { recursive: true });
        }
        return resolved;
    }

    _resolveContainedPath(taskId, filename) {
        const taskDir = this._resolveTaskDir(taskId);
        const safeName = path.basename(filename);
        const resolved = path.resolve(taskDir, safeName);
        const prefix = taskDir.endsWith(path.sep) ? taskDir : taskDir + path.sep;
        if (!resolved.startsWith(prefix)) {
            throw new Error('Unsafe file path rejected');
        }
        return resolved;
    }

    resolveSignedMediaPath(taskId, filename) {
        const cleanTaskId = String(taskId || '').trim();
        if (!/^[a-zA-Z0-9_-]{8,64}$/.test(cleanTaskId)) {
            throw new Error('Invalid task ID');
        }
        const safeName = path.basename(String(filename || ''));
        if (!safeName || safeName === '.' || safeName === '..' || safeName.includes('/') || safeName.includes('\\')) {
            throw new Error('Invalid media filename');
        }
        const taskDir = path.resolve(this.mediaFolder, cleanTaskId);
        const mediaPrefix = this.mediaFolder.endsWith(path.sep) ? this.mediaFolder : this.mediaFolder + path.sep;
        if (!taskDir.startsWith(mediaPrefix)) {
            throw new Error('Unsafe media folder reference');
        }
        const resolved = path.resolve(taskDir, safeName);
        const taskPrefix = taskDir.endsWith(path.sep) ? taskDir : taskDir + path.sep;
        if (!resolved.startsWith(taskPrefix)) {
            throw new Error('Unsafe media path traversal');
        }
        return resolved;
    }

    /**
     * Start a high-speed parallel download task for Audio or Video
     */
    async startDownload(url, quality = '1080p', user = null, externalTaskId = null) {
        const taskId = externalTaskId || crypto.randomUUID();
        const ownerId = user?._id ? String(user._id) : (user?.userId ? String(user.userId) : '');
        const scope = { taskId, ownerId };
        const startTime = Date.now();

        try {
            this.emitProgress({
                taskId,
                percentage: 2,
                status: 'Resolving media stream manifests...',
                speedMBps: 0
            }, scope);

            const streamData = await mediaResolver.resolveSpecificStream(url, quality);
            const safeTitle = this.sanitizeFileName(streamData.title);

            let finalFilePath = '';
            let finalFileSize = streamData.sizeBytes;
            let peakSpeed = 0;

            if (streamData.type === 'audio') {
                // Audio Only Pipeline
                const streamCheck = await validateExternalUrl(streamData.stream?.url, { resolveDns: true });
                if (!streamCheck.valid) {
                    throw new Error(streamCheck.error || 'Unsafe resolved audio stream URL');
                }

                const rawAudioPath = this._resolveContainedPath(taskId, `${safeTitle}_raw.tmp`);
                finalFilePath = this._resolveContainedPath(taskId, `${safeTitle}.mp3`);

                await turboDownloader.downloadFile(streamCheck.url, rawAudioPath, {
                    taskId,
                    ownerId,
                    totalSize: streamData.sizeBytes,
                    concurrency: 8,
                    sliceSizeBytes: 512 * 1024,
                    onProgress: (p) => {
                        if (p.speedMBps > peakSpeed) peakSpeed = p.speedMBps;
                        this.emitProgress({ ...p, taskId }, scope);
                    }
                });

                this.emitProgress({
                    taskId,
                    percentage: 95,
                    status: 'Converting to MP3 with FFmpeg...',
                    speedMBps: peakSpeed
                }, scope);

                // Convert/encode cleanly to MP3
                await ffmpegService.convertToMp3(rawAudioPath, finalFilePath);
                try { fs.unlinkSync(rawAudioPath); } catch {}

            } else if (!streamData.audioStream || !streamData.audioStream.url) {
                // Combined stream (video + audio already together)
                const videoCheck = await validateExternalUrl(streamData.videoStream?.url, { resolveDns: true });
                if (!videoCheck.valid) {
                    throw new Error(videoCheck.error || 'Unsafe resolved video stream URL');
                }
                finalFilePath = this._resolveContainedPath(taskId, `${safeTitle}.mp4`);
                const videoSize = parseInt(streamData.videoStream?.contentLength || '0', 10);

                await turboDownloader.downloadFile(videoCheck.url, finalFilePath, {
                    taskId: `${taskId}_v`,
                    ownerId,
                    totalSize: videoSize,
                    concurrency: 16,
                    sliceSizeBytes: 2 * 1024 * 1024,
                    onProgress: (p) => {
                        if (p.speedMBps > peakSpeed) peakSpeed = p.speedMBps;
                        this.emitProgress({ ...p, taskId }, scope);
                    }
                });
            } else {
                // Separate Video + Audio Muxing Pipeline
                const [videoCheck, audioCheck] = await Promise.all([
                    validateExternalUrl(streamData.videoStream?.url, { resolveDns: true }),
                    validateExternalUrl(streamData.audioStream?.url, { resolveDns: true })
                ]);
                if (!videoCheck.valid) throw new Error(videoCheck.error || 'Unsafe resolved video stream URL');
                if (!audioCheck.valid) throw new Error(audioCheck.error || 'Unsafe resolved audio stream URL');

                const rawVideoPath = this._resolveContainedPath(taskId, `${safeTitle}_vraw.mp4`);
                const rawAudioPath = this._resolveContainedPath(taskId, `${safeTitle}_araw.tmp`);
                finalFilePath = this._resolveContainedPath(taskId, `${safeTitle}.mp4`);

                const videoSize = parseInt(streamData.videoStream.contentLength || '0', 10);
                const audioSize = parseInt(streamData.audioStream.contentLength || '0', 10);
                const combinedTotal = videoSize + audioSize;

                let videoDownloaded = 0;
                let audioDownloaded = 0;

                const updateCombined = () => {
                    const totalNow = videoDownloaded + audioDownloaded;
                    const pct = combinedTotal > 0 ? Math.min(92, Math.round((totalNow / combinedTotal) * 90)) : 0;
                    this.emitProgress({
                        taskId,
                        percentage: pct,
                        bytesDownloaded: totalNow,
                        totalBytes: combinedTotal,
                        speedMBps: peakSpeed,
                        status: `⚡ Turbo Downloading Video + Audio (${(totalNow / 1024 / 1024).toFixed(1)} MB)...`
                    }, scope);
                };

                const videoTask = turboDownloader.downloadFile(videoCheck.url, rawVideoPath, {
                    taskId: taskId + '_v',
                    ownerId,
                    totalSize: videoSize,
                    concurrency: 16,
                    sliceSizeBytes: 2 * 1024 * 1024,
                    onProgress: (p) => {
                        videoDownloaded = p.bytesDownloaded;
                        if (p.speedMBps > peakSpeed) peakSpeed = p.speedMBps;
                        updateCombined();
                    }
                });

                const audioTask = turboDownloader.downloadFile(audioCheck.url, rawAudioPath, {
                    taskId: taskId + '_a',
                    ownerId,
                    totalSize: audioSize,
                    concurrency: 4,
                    sliceSizeBytes: 512 * 1024,
                    onProgress: (p) => {
                        audioDownloaded = p.bytesDownloaded;
                        if (p.speedMBps > peakSpeed) peakSpeed = p.speedMBps;
                        updateCombined();
                    }
                });

                await Promise.all([videoTask, audioTask]);

                this.emitProgress({
                    taskId,
                    percentage: 94,
                    status: 'Muxing Video + Audio with FFmpeg...',
                    speedMBps: peakSpeed
                }, scope);

                await ffmpegService.muxVideoAndAudio(rawVideoPath, rawAudioPath, finalFilePath);
                try {
                    fs.unlinkSync(rawVideoPath);
                    fs.unlinkSync(rawAudioPath);
                } catch {}
            }

            const elapsedSec = (Date.now() - startTime) / 1000;
            const actualSize = fs.existsSync(finalFilePath) ? fs.statSync(finalFilePath).size : finalFileSize;
            const avgSpeed = (actualSize / 1024 / 1024) / Math.max(0.01, elapsedSec);

            // Persist non-PII counters only when database is connected (never store raw URL, title, thumbnail, or filename)
            if (mongoose.connection.readyState === 1) {
                try {
                    const historyRecord = new DownloadHistory({
                        taskId,
                        downloadType: ownerId ? (user?.role === 'admin' ? 'admin' : 'user') : 'guest',
                        platform: 'YouTube',
                        quality: quality,
                        format: path.extname(finalFilePath).replace('.', ''),
                        fileSize: actualSize,
                        downloadSpeedMBps: Number(avgSpeed.toFixed(2)),
                        peakSpeedMBps: Number(peakSpeed.toFixed(2)),
                        status: 'Completed',
                        downloadSource: 'web',
                        userId: ownerId || null,
                        ipAddress: hashIpAddress('local')
                    });
                    await historyRecord.save();
                } catch (dbErr) {
                    console.warn(`[DownloadManager] MongoDB save warning: ${dbErr.message}`);
                }
            }

            const fileName = path.basename(finalFilePath);
            const fileToken = signFileDownloadToken(taskId, fileName, ownerId, 120);
            const downloadUrl = `/api/downloads/media/${encodeURIComponent(taskId)}/${encodeURIComponent(fileName)}?token=${encodeURIComponent(fileToken)}`;

            const finalPayload = {
                taskId,
                success: true,
                title: streamData.title,
                fileName,
                downloadUrl,
                fileSize: actualSize,
                timeSeconds: Number(elapsedSec.toFixed(2)),
                averageSpeedMBps: Number(avgSpeed.toFixed(2)),
                percentage: 100,
                status: 'Download Complete'
            };

            this._emitScoped('download:complete', finalPayload, scope);

            return finalPayload;

        } catch (error) {
            console.error('[DownloadManager] Download failed:', error.message);
            this._removeTaskDirQuietly(taskId);
            this._emitScoped('download:error', { taskId, error: error.message }, scope);
            throw error;
        }
    }
}

module.exports = new DownloadManager();
