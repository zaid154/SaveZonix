/**
 * active-downloads-monitor.js
 * Multi-Playlist Accordion Active Downloads Monitor for Unified Downloads & History page (/Account/Downloads).
 * Integrates with SaveZonix Multi-Batch API & Task Engine.
 */
(function() {
    'use strict';

    const STORAGE_KEY_ACTIVE_JOB = 'sz_active_playlist_job';
    let pollInterval = null;
    const collapsedJobIds = new Set();
    const renderedJobIds = new Set();
    const renderedSingleTaskIds = new Set();
    const jobFilterModes = new Map(); // jobId -> 'all' | 'downloading' | 'completed' | 'queued' | 'failed'
    let isReloadPending = false;

    // DOM Elements
    const activeDownloadsContainer = document.getElementById('activeDownloadsContainer');
    const activeJobsCountBadge = document.getElementById('activeJobsCountBadge');
    const activeGlobalSpeedBadge = document.getElementById('activeGlobalSpeedBadge');
    const btnActiveOpenFolder = document.getElementById('btnActiveOpenFolder');
    const btnActiveCancelAll = document.getElementById('btnActiveCancelAll');
    const activePlaylistsAccordionList = document.getElementById('activePlaylistsAccordionList');

    if (!activeDownloadsContainer || !activePlaylistsAccordionList) return;

    // Initialize Global Header Actions
    if (btnActiveOpenFolder) {
        btnActiveOpenFolder.addEventListener('click', async () => {
            try {
                await fetch('/api/playlist/open-folder', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({})
                });
            } catch { }
        });
    }

    if (btnActiveCancelAll) {
        btnActiveCancelAll.addEventListener('click', async () => {
            if (!confirm('Cancel all running downloads?')) return;
            try {
                btnActiveCancelAll.disabled = true;
                btnActiveCancelAll.textContent = 'Cancelling...';

                await fetch('/api/downloads/cancel-all', { method: 'POST' });

                try {
                    const resp = await fetch('/api/playlist/active-jobs');
                    if (resp.ok) {
                        const jobs = await resp.json();
                        if (Array.isArray(jobs)) {
                            await Promise.all(jobs.map(j => fetch(`/api/playlist/cancel/${j.jobId}`, { method: 'POST' })));
                        }
                    }
                } catch { }

                document.querySelectorAll('.playlist-job-card').forEach(card => {
                    const statusBadge = card.querySelector('.job-status-pill');
                    if (statusBadge) {
                        statusBadge.className = 'job-status-pill status-pill-failed';
                        statusBadge.textContent = 'Cancelled';
                    }
                    card.querySelectorAll('[id^="status_"]').forEach(itemStatus => {
                        itemStatus.textContent = 'Cancelled';
                        itemStatus.style.color = '#94a3b8';
                    });
                });

                setTimeout(() => {
                    pollActiveJobs();
                    btnActiveCancelAll.disabled = false;
                    btnActiveCancelAll.textContent = 'Cancel All';
                }, 300);
            } catch {
                btnActiveCancelAll.disabled = false;
                btnActiveCancelAll.textContent = 'Cancel All';
            }
        });
    }

    function startMonitoring() {
        if (pollInterval) clearInterval(pollInterval);
        pollActiveJobs();
        pollInterval = setInterval(pollActiveJobs, 1000);
    }

    window.activeMonitor = { pollNow: pollActiveJobs };

    window.cancelSingleActiveTask = async function(taskId) {
        if (!confirm('Cancel this download?')) return;
        try {
            await fetch(`/api/cancel/${taskId}`, { method: 'POST' });
            const card = document.getElementById(`singleTaskCard_${taskId}`);
            if (card) card.remove();
            renderedSingleTaskIds.delete(taskId);
            pollActiveJobs();
        } catch { }
    };

    async function pollActiveJobs() {
        try {
            let activeJobs = [];
            let singleTasks = [];

            try {
                const resp = await fetch('/api/downloads/active-all');
                if (resp.ok) {
                    const data = await resp.json();
                    activeJobs = Array.isArray(data.playlistJobs) ? data.playlistJobs : [];
                    singleTasks = Array.isArray(data.singleDownloads) ? data.singleDownloads : [];
                }
            } catch {
                try {
                    const resp = await fetch('/api/playlist/active-jobs');
                    if (resp.ok) {
                        activeJobs = await resp.json();
                    }
                } catch { }
            }

            if (!Array.isArray(activeJobs)) activeJobs = [];
            if (!Array.isArray(singleTasks)) singleTasks = [];

            if (activeJobs.length === 0) {
                const raw = localStorage.getItem(STORAGE_KEY_ACTIVE_JOB);
                if (raw) {
                    try {
                        const session = JSON.parse(raw);
                        if (session && session.jobId) {
                            const singleResp = await fetch(`/api/playlist/status/${session.jobId}`);
                            if (singleResp.ok) {
                                const singleJob = await singleResp.json();
                                if (singleJob && singleJob.status !== 'Completed' && singleJob.status !== 'Cancelled' && singleJob.status !== 'Failed' && singleJob.status !== 'Completed with Errors') {
                                    activeJobs = [singleJob];
                                } else {
                                    localStorage.removeItem(STORAGE_KEY_ACTIVE_JOB);
                                }
                            } else {
                                localStorage.removeItem(STORAGE_KEY_ACTIVE_JOB);
                            }
                        }
                    } catch { }
                }
            }

            const currentActiveJobs = activeJobs.filter(j => {
                const hasPendingWork = (j.activeCount > 0 || j.queuedCount > 0);
                const isOngoing = (j.status === 'Running' || j.status === 'Downloading' || j.status === 'Queued' || j.status === 'Pending') && !j.endTime;
                return hasPendingWork || isOngoing;
            });

            const currentSingleTasks = singleTasks.filter(t => {
                if (t.isCompleted || t.isError || t.isPaused) return false;
                const st = (t.status || '').toLowerCase().trim();
                const pct = Number(t.progress ?? t.percent ?? 0);
                if (pct >= 100 && st === 'download complete') return false;
                return true;
            });

            if (currentActiveJobs.length === 0 && currentSingleTasks.length === 0) {
                if ((renderedJobIds.size > 0 || renderedSingleTaskIds.size > 0) && !isReloadPending) {
                    isReloadPending = true;
                    setTimeout(() => {
                        window.location.reload();
                    }, 2200);
                } else if (!isReloadPending) {
                    hideActivePanel();
                }
                return;
            }

            renderMultiJobs(currentActiveJobs, currentSingleTasks);
        } catch (err) {
            console.error('[ActiveMonitor] Poll error:', err);
        }
    }

    function renderMultiJobs(jobs, singleTasks = []) {
        activeDownloadsContainer.style.display = 'block';

        let globalSpeedSum = 0;
        let totalActiveStreams = 0;
        let totalPendingVideos = 0;

        jobs.forEach(job => {
            totalPendingVideos += ((job.activeCount || 0) + (job.queuedCount || 0));
            let jobSpeed = 0;
            if (Array.isArray(job.items)) {
                job.items.forEach(it => {
                    if (it.speedMBps && it.speedMBps > 0) {
                        jobSpeed += it.speedMBps;
                        totalActiveStreams++;
                    }
                });
            }
            if (jobSpeed <= 0 && job.overallSpeedMBps && job.overallSpeedMBps > 0) {
                jobSpeed = job.overallSpeedMBps;
                if (totalActiveStreams === 0 && (job.activeCount || 0) > 0) {
                    totalActiveStreams += job.activeCount;
                }
            }
            globalSpeedSum += jobSpeed;
        });

        singleTasks.forEach(t => {
            if (t.speedMBps && t.speedMBps > 0) {
                globalSpeedSum += t.speedMBps;
            }
            if (t.activeThreads && t.activeThreads > 0) {
                totalActiveStreams += t.activeThreads;
            }
        });

        globalSpeedSum = Math.round(globalSpeedSum * 10) / 10;

        if (activeJobsCountBadge) {
            if (jobs.length > 0 && singleTasks.length > 0) {
                activeJobsCountBadge.textContent = `${jobs.length} Playlist(s) • ${singleTasks.length} Stream(s)`;
            } else if (jobs.length > 0) {
                activeJobsCountBadge.textContent = `${jobs.length} Playlist${jobs.length > 1 ? 's' : ''} (${totalPendingVideos} queued)`;
            } else {
                activeJobsCountBadge.textContent = `${singleTasks.length} Active Download${singleTasks.length > 1 ? 's' : ''}`;
            }
        }

        if (activeGlobalSpeedBadge) {
            if (globalSpeedSum > 0) {
                activeGlobalSpeedBadge.className = 'active-speed-badge';
                activeGlobalSpeedBadge.innerHTML = `<span class="speed-pulse-icon">⚡</span> Total: ${formatSpeed(globalSpeedSum)} ${totalActiveStreams > 0 ? `<span class="active-streams-label">(${totalActiveStreams} turbo streams)</span>` : ''}`;
            } else {
                activeGlobalSpeedBadge.className = 'active-speed-badge zero-speed';
                activeGlobalSpeedBadge.textContent = '⚡ 0.0 MB/s';
            }
        }

        const liveSingleIds = new Set(singleTasks.map(t => t.taskId));
        renderedSingleTaskIds.forEach(id => {
            if (!liveSingleIds.has(id)) {
                const el = document.getElementById(`singleTaskCard_${id}`);
                if (el) el.remove();
                renderedSingleTaskIds.delete(id);
            }
        });

        singleTasks.forEach(task => {
            renderSingleTaskCard(task);
        });

        const liveJobIds = new Set(jobs.map(j => j.jobId));
        renderedJobIds.forEach(id => {
            if (!liveJobIds.has(id)) {
                const el = document.getElementById(`jobCard_${id}`);
                if (el) el.remove();
                renderedJobIds.delete(id);
                jobFilterModes.delete(id);
            }
        });

        jobs.forEach((job, index) => {
            renderSingleJobCard(job, index);
            syncHistoryPlaylistRow(job);
        });
    }

    function syncHistoryPlaylistRow(job) {
        try {
            const totalVideos = Math.max(1, job.totalVideos || (job.items ? job.items.length : 0));
            const completed = job.completedCount || 0;
            const pct = Math.min(100, Math.max(0, Math.round((completed / totalVideos) * 100)));

            let liveSpeed = 0;
            let combinedBytes = 0;
            if (Array.isArray(job.items)) {
                job.items.forEach(it => {
                    if (it.speedMBps > 0) liveSpeed += it.speedMBps;
                    combinedBytes += (it.bytesDownloaded || 0);
                });
            }
            if (liveSpeed <= 0 && job.overallSpeedMBps > 0) liveSpeed = job.overallSpeedMBps;
            liveSpeed = Math.round(liveSpeed * 10) / 10;

            const rows = document.querySelectorAll('.history-pl-group-row');
            rows.forEach(row => {
                const rowJobId = row.getAttribute('data-job-id');
                if (!rowJobId || rowJobId !== job.jobId) return;

                const countEl = row.querySelector('.js-pl-hist-count, .file-name-sub .file-text');
                if (countEl) countEl.textContent = `${completed} of ${totalVideos} completed`;

                const pctEl = row.querySelector('.js-pl-hist-pct');
                if (pctEl) pctEl.textContent = `${pct}%`;

                const fillEl = row.querySelector('.js-pl-hist-fill');
                if (fillEl) fillEl.style.width = `${pct}%`;

                const sizeEl = row.querySelector('.js-pl-live-size');
                if (sizeEl && combinedBytes > 0) sizeEl.textContent = formatBytes(combinedBytes);

                const speedEl = row.querySelector('.js-pl-live-speed');
                if (speedEl) {
                    speedEl.textContent = liveSpeed > 0 ? `⚡ ${formatSpeed(liveSpeed)} • Combined` : 'Combined';
                    speedEl.className = liveSpeed > 0 ? 'speed-live js-pl-live-speed' : 'threads-text js-pl-live-speed';
                }
            });

            const nestedCounts = document.querySelectorAll('.js-pl-nested-counts');
            nestedCounts.forEach(el => {
                if (el.getAttribute('data-job-id') !== job.jobId) return;
                const failed = job.failedCount || 0;
                el.textContent = `(${completed} / ${totalVideos} Completed${failed > 0 ? ` • ${failed} Failed` : ''})`;
            });
        } catch { }
    }

    function renderSingleTaskCard(task) {
        renderedSingleTaskIds.add(task.taskId);

        let card = document.getElementById(`singleTaskCard_${task.taskId}`);
        const pct = Math.min(100, Math.max(0, Math.round(task.percentage || 0)));
        const speed = task.speedMBps || 0;
        const title = cleanDisplayTitle(task.title || task.fileName || 'Active Download');
        const threads = task.activeThreads || task.concurrency || 16;
        const downloadedBytes = task.totalBytesDownloaded || 0;
        const estBytes = task.estimatedTotalBytes || 0;
        const statusText = task.status || (task.isMerging ? 'Merging Audio & Video...' : 'Downloading in Parallel...');

        if (!card) {
            card = document.createElement('div');
            card.id = `singleTaskCard_${task.taskId}`;
            card.className = 'single-task-active-card playlist-job-card';
            card.style.marginBottom = '12px';
            card.innerHTML = `
                <div class="playlist-job-header" style="display: flex; align-items: center; justify-content: space-between; padding: 14px 18px;">
                    <div class="job-header-left" style="display: flex; align-items: center; gap: 12px; min-width: 0; flex: 1;">
                        <div class="media-thumb-container" style="width: 44px; height: 44px; min-width: 44px; border-radius: 8px; overflow: hidden; background: #1e293b; display: flex; align-items: center; justify-content: center; flex-shrink: 0;">
                            ${task.thumbnailUrl ? `<img src="${escapeHtml(safeHttpUrl(task.thumbnailUrl))}" style="width: 100%; height: 100%; object-fit: cover;" data-fallback-emoji="🎬" /><span class="active-thumb-fallback" style="display:none; font-size:20px;">🎬</span>` : `<span style="font-size: 20px;">🎬</span>`}
                        </div>
                        <div class="job-info-wrap" style="min-width: 0; flex: 1;">
                            <h3 class="job-title" title="${escapeHtml(title)}" style="font-size: 13.5px; font-weight: 700; color: #f8fafc; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; margin: 0 0 4px 0;">
                                <span class="pl-code-pill" style="margin-right: 6px; background: rgba(14, 165, 233, 0.15); color: #38bdf8; border: 1px solid rgba(14, 165, 233, 0.3); font-size: 10.5px; padding: 1px 6px; border-radius: 4px;">STREAM</span>${escapeHtml(title)}
                            </h3>
                            <div class="job-meta-line" style="display: flex; gap: 8px; align-items: center; font-size: 11.5px; color: #94a3b8; flex-wrap: wrap;">
                                <span id="stPct_${task.taskId}" style="color: #38bdf8; font-weight: 700;">${pct}%</span>
                                <span>•</span>
                                <span id="stBytes_${task.taskId}">${formatBytes(downloadedBytes)} ${estBytes > 0 ? '/ ' + formatBytes(estBytes) : ''}</span>
                                <span>•</span>
                                <span>${threads} workers</span>
                                <span id="stStatus_${task.taskId}" style="color: #a5f3fc;">• ${escapeHtml(statusText)}</span>
                            </div>
                        </div>
                    </div>
                    <div class="job-header-center" style="margin: 0 16px;">
                        <span class="active-speed-badge ${speed > 0 ? '' : 'zero-speed'}" id="stSpeed_${task.taskId}">
                            ⚡ ${formatSpeed(speed)}
                        </span>
                    </div>
                    <div class="job-header-actions" style="display: flex; gap: 8px; align-items: center; flex-shrink: 0;">
                        <button type="button" class="btn-job-action btn-job-cancel" data-cancel-task="${escapeHtml(task.taskId)}" title="Cancel this download">
                            Cancel
                        </button>
                    </div>
                </div>
                <div class="job-progress-bar-wrap" style="padding: 0 18px 14px 18px;">
                    <div class="active-overall-track">
                        <div class="active-overall-fill" id="stFill_${task.taskId}" style="width: ${pct}%;"></div>
                    </div>
                </div>
            `;
            activePlaylistsAccordionList.prepend(card);
        } else {
            const pctEl = document.getElementById(`stPct_${task.taskId}`);
            if (pctEl) pctEl.textContent = `${pct}%`;

            const bytesEl = document.getElementById(`stBytes_${task.taskId}`);
            if (bytesEl) bytesEl.textContent = `${formatBytes(downloadedBytes)} ${estBytes > 0 ? '/ ' + formatBytes(estBytes) : ''}`;

            const statusEl = document.getElementById(`stStatus_${task.taskId}`);
            if (statusEl) statusEl.textContent = `• ${statusText}`;

            const speedEl = document.getElementById(`stSpeed_${task.taskId}`);
            if (speedEl) {
                speedEl.className = `active-speed-badge ${speed > 0 ? '' : 'zero-speed'}`;
                speedEl.textContent = `⚡ ${formatSpeed(speed)}`;
            }

            const fillEl = document.getElementById(`stFill_${task.taskId}`);
            if (fillEl) fillEl.style.width = `${pct}%`;
        }
    }

    function renderSingleJobCard(job) {
        renderedJobIds.add(job.jobId);

        let card = document.getElementById(`jobCard_${job.jobId}`);
        const isCollapsed = collapsedJobIds.has(job.jobId);
        const isDone = job.status === 'Completed';
        const cleanJobTitle = cleanDisplayTitle(job.playlistTitle || 'YouTube Playlist') || 'YouTube Playlist';

        let jobSpeedSum = 0;
        let downloadingCount = 0;
        let completedCount = job.completedCount || 0;
        let queuedCount = 0;
        let failedCount = 0;

        if (Array.isArray(job.items) && job.items.length > 0) {
            let calcCompleted = 0;
            job.items.forEach(it => {
                if (it.speedMBps && it.speedMBps > 0) {
                    jobSpeedSum += it.speedMBps;
                }
                if (it.status === 'Completed') calcCompleted++;
                else if (it.status === 'Failed' || it.status === 'Cancelled') failedCount++;
                else if (it.status === 'Pending') queuedCount++;
                else downloadingCount++;
            });
            completedCount = Math.max(completedCount, calcCompleted);
        } else {
            queuedCount = job.queuedCount || 0;
            downloadingCount = job.activeCount || 0;
            failedCount = job.failedCount || 0;
        }

        const effectiveSpeed = (job.overallSpeedMBps && job.overallSpeedMBps > 0)
            ? job.overallSpeedMBps
            : Math.round(jobSpeedSum * 10) / 10;

        const totalVideos = (job.totalVideos || (job.items ? job.items.length : 0)) || 1;
        // Exact synchronized completion percentage shared identically between header badge & progress bar
        const effectivePct = Math.min(100, Math.max(0, Math.round((completedCount / totalVideos) * 100)));

        if (!jobFilterModes.has(job.jobId)) {
            jobFilterModes.set(job.jobId, 'all');
        }
        const activeFilter = jobFilterModes.get(job.jobId) || 'all';

        if (!card) {
            card = document.createElement('div');
            card.id = `jobCard_${job.jobId}`;
            card.className = `playlist-job-card ${isCollapsed ? 'collapsed' : ''} ${isDone ? 'job-completed' : ''}`;
            card.innerHTML = `
                <div class="playlist-job-header" data-jobid="${job.jobId}">
                    <div class="job-header-left">
                        <div class="job-info-wrap">
                            <h3 class="job-title" title="${escapeHtml(cleanJobTitle)}">
                                ${job.playlistCode ? `<span class="pl-code-pill" style="margin-right: 6px;">${escapeHtml(job.playlistCode)}</span>` : ''}${escapeHtml(cleanJobTitle)}
                            </h3>
                            <div class="job-meta-line">
                                <span id="jobStatusText_${job.jobId}">
                                    ${completedCount} / ${totalVideos} Completed
                                </span>
                                ${failedCount > 0 ? `<span style="color:#f43f5e;" id="jobFailedText_${job.jobId}">• ${failedCount} Failed</span>` : `<span id="jobFailedText_${job.jobId}" style="display:none;"></span>`}
                                <span id="jobTiming_${job.jobId}" class="job-timing-info" style="color: #94a3b8; font-size: 11.5px; margin-left: 6px;"></span>
                            </div>
                        </div>
                    </div>
                    <div class="job-header-center">
                        <span class="active-speed-badge ${effectiveSpeed > 0 ? '' : 'zero-speed'}" id="jobSpeedBadge_${job.jobId}">
                            ${effectiveSpeed > 0 ? `${formatSpeed(effectiveSpeed)}${job.peakSpeedMBps > 0 ? ` <span style="font-size:10.5px; opacity:0.85; margin-left:4px;">(Peak: ${formatSpeed(job.peakSpeedMBps)})</span>` : ''}` : (job.peakSpeedMBps > 0 ? `Peak: ${formatSpeed(job.peakSpeedMBps)}` : '0.0 MB/s')}
                        </span>
                        <span class="job-percent-badge" id="jobPercentBadge_${job.jobId}">
                            ${effectivePct}%
                        </span>
                    </div>
                    <div class="job-header-right">
                        <span id="jobRetryAllWrap_${job.jobId}">
                            ${failedCount > 0 ? `
                                <button type="button" class="btn-active-ctrl btn-job-retry-all" data-jobid="${job.jobId}" title="Retry all failed videos">
                                    Retry Failed (${failedCount})
                                </button>
                            ` : ''}
                        </span>
                        <button type="button" class="btn-active-ctrl btn-job-folder" data-folder="${escapeHtml(job.outputFolder || '')}" title="Open Folder">
                            Open
                        </button>
                        ${!isDone ? `
                            <button type="button" class="btn-active-ctrl btn-active-cancel btn-job-cancel" data-jobid="${job.jobId}" title="Cancel this playlist">
                                Cancel
                            </button>
                        ` : ''}
                        <button type="button" class="btn-job-toggle" data-jobid="${job.jobId}" title="Toggle items view">
                            <span class="job-toggle-icon">▼</span>
                        </button>
                    </div>
                </div>
                <div class="playlist-job-body" id="jobBody_${job.jobId}">
                    <div class="active-overall-summary">
                        <div class="active-overall-track">
                            <div class="active-overall-fill" id="jobOverallFill_${job.jobId}" style="width: ${effectivePct}%;"></div>
                        </div>
                        <div class="active-subfilter-row" id="jobFilterBar_${job.jobId}">
                            ${renderFilterTabsHtml(job.jobId, activeFilter, totalVideos, downloadingCount, completedCount, queuedCount, failedCount)}
                        </div>
                    </div>
                    <div class="active-items-list" id="jobItemsList_${job.jobId}"></div>
                </div>
            `;

            const headerEl = card.querySelector('.playlist-job-header');
            headerEl.addEventListener('click', (e) => {
                if (e.target.closest('.btn-job-folder') || e.target.closest('.btn-job-cancel') || e.target.closest('.btn-job-retry-all')) {
                    return;
                }
                toggleCardCollapse(job.jobId);
            });

            const filterBar = card.querySelector(`#jobFilterBar_${job.jobId}`);
            if (filterBar) {
                filterBar.addEventListener('click', (e) => {
                    const tabBtn = e.target.closest('.active-filter-pill');
                    if (!tabBtn) return;
                    const mode = tabBtn.dataset.filter || 'all';
                    jobFilterModes.set(job.jobId, mode);
                    filterBar.querySelectorAll('.active-filter-pill').forEach(b => {
                        b.classList.toggle('is-active', b.dataset.filter === mode);
                    });
                    renderJobVideoItems(job);
                });
            }

            bindRetryAllBtn(card, job.jobId);

            const folderBtn = card.querySelector('.btn-job-folder');
            if (folderBtn) {
                folderBtn.addEventListener('click', async (e) => {
                    e.stopPropagation();
                    const folder = e.currentTarget.dataset.folder;
                    try {
                        await fetch('/api/playlist/open-folder', {
                            method: 'POST',
                            headers: { 'Content-Type': 'application/json' },
                            body: JSON.stringify({ outputFolder: folder })
                        });
                    } catch { }
                });
            }

            const cancelBtn = card.querySelector('.btn-job-cancel');
            if (cancelBtn) {
                cancelBtn.addEventListener('click', async (e) => {
                    e.stopPropagation();
                    if (!confirm(`Cancel playlist "${cleanJobTitle}"?`)) return;
                    try {
                        cancelBtn.disabled = true;
                        cancelBtn.textContent = '...';
                        await fetch(`/api/playlist/cancel/${job.jobId}`, { method: 'POST' });
                        setTimeout(pollActiveJobs, 300);
                    } catch { }
                });
            }

            activePlaylistsAccordionList.appendChild(card);
        } else {
            const retryAllWrap = document.getElementById(`jobRetryAllWrap_${job.jobId}`);
            if (retryAllWrap) {
                if (failedCount > 0) {
                    if (!retryAllWrap.querySelector('.btn-job-retry-all')) {
                        retryAllWrap.innerHTML = `
                            <button type="button" class="btn-active-ctrl btn-job-retry-all" data-jobid="${job.jobId}" title="Retry all failed videos">
                                Retry Failed (${failedCount})
                            </button>
                        `;
                        bindRetryAllBtn(retryAllWrap, job.jobId);
                    } else {
                        const existingBtn = retryAllWrap.querySelector('.btn-job-retry-all');
                        if (existingBtn && !existingBtn.disabled) {
                            existingBtn.textContent = `Retry Failed (${failedCount})`;
                        }
                    }
                } else {
                    retryAllWrap.innerHTML = '';
                }
            }

            const statusTextEl = document.getElementById(`jobStatusText_${job.jobId}`);
            if (statusTextEl) {
                statusTextEl.textContent = `${completedCount} / ${totalVideos} Completed`;
            }

            const failedTextEl = document.getElementById(`jobFailedText_${job.jobId}`);
            if (failedTextEl) {
                if (failedCount > 0) {
                    failedTextEl.textContent = `• ${failedCount} Failed`;
                    failedTextEl.style.display = 'inline';
                } else {
                    failedTextEl.style.display = 'none';
                }
            }

            const jobTimingEl = document.getElementById(`jobTiming_${job.jobId}`);
            if (jobTimingEl) {
                const jStart = formatTimeStr(job.startTime);
                const jEnd = formatTimeStr(job.endTime);
                jobTimingEl.textContent = jStart ? `• Started ${jStart}${jEnd ? ` — Finished ${jEnd}` : ''}` : '';
            }

            const speedBadgeEl = document.getElementById(`jobSpeedBadge_${job.jobId}`);
            if (speedBadgeEl) {
                if (effectiveSpeed > 0) {
                    speedBadgeEl.className = 'active-speed-badge';
                    speedBadgeEl.innerHTML = `${formatSpeed(effectiveSpeed)}${job.peakSpeedMBps > 0 ? ` <span style="font-size:10.5px; opacity:0.85; margin-left:4px;">(Peak: ${formatSpeed(job.peakSpeedMBps)})</span>` : ''}`;
                } else {
                    speedBadgeEl.className = 'active-speed-badge zero-speed';
                    speedBadgeEl.textContent = job.peakSpeedMBps > 0 ? `Peak: ${formatSpeed(job.peakSpeedMBps)}` : '0.0 MB/s';
                }
            }

            const percentBadgeEl = document.getElementById(`jobPercentBadge_${job.jobId}`);
            if (percentBadgeEl) percentBadgeEl.textContent = `${effectivePct}%`;

            const fillEl = document.getElementById(`jobOverallFill_${job.jobId}`);
            if (fillEl) fillEl.style.width = `${effectivePct}%`;

            const filterBar = document.getElementById(`jobFilterBar_${job.jobId}`);
            if (filterBar) {
                filterBar.innerHTML = renderFilterTabsHtml(job.jobId, activeFilter, totalVideos, downloadingCount, completedCount, queuedCount, failedCount);
            }

            if (isDone) {
                card.classList.add('job-completed');
                const cancelBtn = card.querySelector('.btn-job-cancel');
                if (cancelBtn) cancelBtn.remove();
            }
        }

        renderJobVideoItems(job);
    }

    function renderFilterTabsHtml(jobId, activeFilter, total, downloading, completed, queued, failed) {
        const tabs = [
            { id: 'all', label: `All (${total})` },
            { id: 'downloading', label: `Downloading (${downloading})` },
            { id: 'completed', label: `Completed (${completed})` },
            { id: 'queued', label: `Queued (${queued})` }
        ];
        if (failed > 0) tabs.push({ id: 'failed', label: `Failed (${failed})` });

        const btns = tabs.map(t => `
            <button type="button" class="active-filter-pill ${activeFilter === t.id ? 'is-active' : ''}" data-filter="${t.id}">
                ${t.label}
            </button>
        `).join('');
        return `${btns}<span class="active-pin-hint">Active streams pinned to top</span>`;
    }

    function getStatusRank(item) {
        if (item.status === 'Completed') return 3;
        if (item.status === 'Pending') return 2;
        if (item.status === 'Failed' || item.status === 'Cancelled') return 1;
        return 0; // Active / Downloading / Analyzing / Muxing pinned to top
    }

    function matchesFilter(item, mode) {
        if (mode === 'all') return true;
        if (mode === 'downloading') return item.status !== 'Completed' && item.status !== 'Pending' && item.status !== 'Failed' && item.status !== 'Cancelled';
        if (mode === 'completed') return item.status === 'Completed';
        if (mode === 'queued') return item.status === 'Pending';
        if (mode === 'failed') return item.status === 'Failed' || item.status === 'Cancelled';
        return true;
    }

    function buildStreamBadgeText(item) {
        const q = (item.resolvedQuality || '').trim();
        const c = (item.resolvedCodec || '').trim();
        if (q && c) return `${q} ${c}`;
        if (q) return q;
        return '';
    }

    function toggleCardCollapse(jobId) {
        const card = document.getElementById(`jobCard_${jobId}`);
        if (!card) return;

        if (collapsedJobIds.has(jobId)) {
            collapsedJobIds.delete(jobId);
            card.classList.remove('collapsed');
        } else {
            collapsedJobIds.add(jobId);
            card.classList.add('collapsed');
        }
    }

    function renderJobVideoItems(job) {
        const listContainer = document.getElementById(`jobItemsList_${job.jobId}`);
        if (!listContainer) return;

        const filterMode = jobFilterModes.get(job.jobId) || 'all';
        const sortedItems = [...(job.items || [])]
            .filter(item => matchesFilter(item, filterMode))
            .sort((a, b) => {
                const rankDiff = getStatusRank(a) - getStatusRank(b);
                if (rankDiff !== 0) return rankDiff;
                return (a.index || 0) - (b.index || 0);
            });

        const visibleIds = new Set(sortedItems.map(i => `activeRow_${job.jobId}_${i.videoId}`));
        Array.from(listContainer.children).forEach(child => {
            if (child.id && child.id.startsWith(`activeRow_${job.jobId}_`) && !visibleIds.has(child.id)) {
                child.remove();
            }
        });

        sortedItems.forEach(item => {
            const rowId = `activeRow_${job.jobId}_${item.videoId}`;
            let row = document.getElementById(rowId);

            const isDone = item.status === 'Completed';
            const isFailed = item.status === 'Failed' || item.status === 'Cancelled';
            const isBusy = !isDone && !isFailed && item.status !== 'Pending';
            const isTurbo = isBusy && item.status && item.status.includes('Turbo');

            const speedText = item.speedMBps > 0 ? formatSpeed(item.speedMBps) : '';
            let sizeText = '';
            if (item.bytesDownloaded > 0) {
                sizeText = formatBytes(item.bytesDownloaded);
            }

            let fillCls = '';
            if (isDone) fillCls = 'fill-done';
            else if (isFailed) fillCls = 'fill-failed';

            const itemPct = Math.round(item.percentage || 0);
            const indexStr = item.index < 10 ? `0${item.index}` : `${item.index}`;
            const displaySubId = item.subId || (job.playlistCode ? `${job.playlistCode} #${indexStr}` : `#${indexStr}`);
            const ytFallback = item.videoId ? `https://i.ytimg.com/vi/${item.videoId}/hqdefault.jpg` : '/icons/icon48.png';
            const thumb = item.thumbnailUrl || ytFallback;
            const title = cleanDisplayTitle(item.title || `Video #${indexStr}`) || `Video #${indexStr}`;
            const streamBadge = buildStreamBadgeText(item);

            const statusHtml = isDone
                ? `<span class="inline-check">✓</span><span>Completed</span>`
                : `${isTurbo ? '⚡ ' : ''}${escapeHtml(item.status)}`;
            const statusClass = `active-item-status-tag ${isDone ? 'status-done-inline' : isFailed ? 'status-failed-inline' : isTurbo ? 'status-turbo' : ''}`;

            if (!row) {
                row = document.createElement('div');
                row.id = rowId;
                row.className = `active-item-row ${isBusy ? 'is-pinned-active' : ''}`;
                row.innerHTML = `
                    <span class="active-item-index pl-sub-id-badge" title="${escapeHtml(displaySubId)}">${escapeHtml(displaySubId)}</span>
                    <img src="${escapeHtml(safeHttpUrl(thumb, ytFallback))}" data-yt-fallback="${escapeHtml(ytFallback)}" alt="Thumb" class="active-item-thumb" />
                    <div class="active-item-details">
                        <div class="active-item-title-wrap">
                            <span class="active-item-title" title="${escapeHtml(title)}">${escapeHtml(title)}</span>
                            <div class="active-item-right-status">
                                <span class="${statusClass}" id="status_${job.jobId}_${item.videoId}">${statusHtml}</span>
                                <span class="active-item-controls" id="controls_${job.jobId}_${item.videoId}">
                                    ${isFailed ? `<button type="button" class="btn-item-action-sm btn-item-retry" data-videoid="${item.videoId}" title="Retry">Retry</button>` : ''}
                                    ${isBusy || item.status === 'Pending' ? `<button type="button" class="btn-item-action-sm btn-item-cancel" data-videoid="${item.videoId}" title="Cancel">✕</button>` : ''}
                                </span>
                            </div>
                        </div>
                        ${isFailed && item.errorMessage ? `<div class="active-item-error-callout" id="err_${job.jobId}_${item.videoId}" style="color: #f43f5e; font-size: 11px; margin-top: 2px;">⚠️ ${escapeHtml(item.errorMessage)}</div>` : `<div class="active-item-error-callout" id="err_${job.jobId}_${item.videoId}" style="display:none; color: #f43f5e; font-size: 11px; margin-top: 2px;"></div>`}
                        <div class="active-item-track">
                            <div class="active-item-fill ${fillCls}" id="fill_${job.jobId}_${item.videoId}" style="width:${itemPct}%;"></div>
                        </div>
                        <div class="active-item-meta">
                            <div class="active-item-meta-left">
                                <span id="meta_${job.jobId}_${item.videoId}" class="active-meta-size">${itemPct}%${sizeText ? ` • ${sizeText}` : ''}</span>
                                <span id="streamBadge_${job.jobId}_${item.videoId}" class="active-stream-badge" style="${streamBadge ? '' : 'display:none;'}">${escapeHtml(streamBadge)}</span>
                            </div>
                            <span id="telem_${job.jobId}_${item.videoId}" class="active-item-telem">${formatTelemetryHtml(item)}</span>
                            <span id="speed_${job.jobId}_${item.videoId}" class="active-speed-text ${speedText ? 'speed-active' : ''}">${speedText}</span>
                        </div>
                    </div>
                `;

                bindItemButtons(row, job.jobId);

                const imgEl = row.querySelector('.active-item-thumb');
                if (imgEl) {
                    imgEl.addEventListener('error', () => {
                        const fallbackYt = imgEl.dataset.ytFallback;
                        if (fallbackYt && imgEl.src !== fallbackYt && !imgEl.dataset.ytTried) {
                            imgEl.dataset.ytTried = '1';
                            imgEl.src = fallbackYt;
                        } else if (!imgEl.dataset.fallbackApplied) {
                            imgEl.dataset.fallbackApplied = '1';
                            imgEl.src = '/icons/icon48.png';
                        }
                    });
                }

                listContainer.appendChild(row);
            } else {
                row.className = `active-item-row ${isBusy ? 'is-pinned-active' : ''}`;
                listContainer.appendChild(row); // maintains pinned/sorted order without rebuilding DOM

                const statusEl = document.getElementById(`status_${job.jobId}_${item.videoId}`);
                if (statusEl) {
                    statusEl.className = statusClass;
                    statusEl.innerHTML = statusHtml;
                }

                const errEl = document.getElementById(`err_${job.jobId}_${item.videoId}`);
                if (errEl) {
                    if (isFailed && item.errorMessage) {
                        errEl.textContent = `⚠️ ${item.errorMessage}`;
                        errEl.style.display = 'block';
                    } else {
                        errEl.style.display = 'none';
                    }
                }

                const fillEl = document.getElementById(`fill_${job.jobId}_${item.videoId}`);
                if (fillEl) {
                    fillEl.className = `active-item-fill ${fillCls}`;
                    fillEl.style.width = `${itemPct}%`;
                }

                const metaEl = document.getElementById(`meta_${job.jobId}_${item.videoId}`);
                if (metaEl) {
                    metaEl.textContent = `${itemPct}%${sizeText ? ` • ${sizeText}` : ''}`;
                }

                const badgeEl = document.getElementById(`streamBadge_${job.jobId}_${item.videoId}`);
                if (badgeEl) {
                    if (streamBadge) {
                        badgeEl.textContent = streamBadge;
                        badgeEl.style.display = 'inline-flex';
                    } else {
                        badgeEl.style.display = 'none';
                    }
                }

                const telemEl = document.getElementById(`telem_${job.jobId}_${item.videoId}`);
                if (telemEl) {
                    telemEl.innerHTML = formatTelemetryHtml(item);
                }

                const speedEl = document.getElementById(`speed_${job.jobId}_${item.videoId}`);
                if (speedEl) {
                    speedEl.textContent = speedText;
                    speedEl.className = `active-speed-text ${speedText ? 'speed-active' : ''}`;
                }

                const controlsEl = document.getElementById(`controls_${job.jobId}_${item.videoId}`);
                if (controlsEl) {
                    if (isDone) {
                        controlsEl.innerHTML = '';
                    } else if (isFailed && !controlsEl.querySelector('.btn-item-retry')) {
                        controlsEl.innerHTML = `<button type="button" class="btn-item-action-sm btn-item-retry" data-videoid="${item.videoId}" title="Retry">Retry</button>`;
                        bindItemButtons(row, job.jobId);
                    } else if ((isBusy || item.status === 'Pending') && !controlsEl.querySelector('.btn-item-cancel')) {
                        controlsEl.innerHTML = `<button type="button" class="btn-item-action-sm btn-item-cancel" data-videoid="${item.videoId}" title="Cancel">✕</button>`;
                        bindItemButtons(row, job.jobId);
                    }
                }
            }
        });
    }

    function bindItemButtons(row, jobId) {
        const retryBtn = row.querySelector('.btn-item-retry');
        if (retryBtn && !retryBtn.dataset.bound) {
            retryBtn.dataset.bound = '1';
            retryBtn.addEventListener('click', async (e) => {
                const vid = e.currentTarget.dataset.videoid;
                await fetch('/api/playlist/retry-item', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ jobId, videoId: vid })
                });
                pollActiveJobs();
            });
        }

        const cancelBtn = row.querySelector('.btn-item-cancel');
        if (cancelBtn && !cancelBtn.dataset.bound) {
            cancelBtn.dataset.bound = '1';
            cancelBtn.addEventListener('click', async (e) => {
                e.stopPropagation();
                const vid = e.currentTarget.dataset.videoid;
                cancelBtn.disabled = true;
                cancelBtn.textContent = '...';
                const statusTag = document.getElementById(`status_${jobId}_${vid}`);
                if (statusTag) {
                    statusTag.textContent = 'Cancelled';
                    statusTag.style.color = '#94a3b8';
                }
                await fetch('/api/playlist/cancel-item', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ jobId, videoId: vid })
                });
                setTimeout(pollActiveJobs, 300);
            });
        }
    }

    function hideActivePanel() {
        if (activeDownloadsContainer) activeDownloadsContainer.style.display = 'none';
    }

    function bindRetryAllBtn(parent, jobId) {
        const btn = parent.querySelector('.btn-job-retry-all');
        if (btn) {
            btn.addEventListener('click', async (e) => {
                e.stopPropagation();
                btn.disabled = true;
                btn.innerHTML = '⏳ Retrying...';
                try {
                    await fetch(`/api/playlist/retry-all-failed/${jobId}`, { method: 'POST' });
                    setTimeout(pollActiveJobs, 500);
                } catch {
                    btn.disabled = false;
                    btn.innerHTML = 'Retry Failed';
                }
            });
        }
    }

    function formatTimeStr(isoString) {
        if (!isoString) return '';
        try {
            const d = new Date(isoString);
            return d.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: true });
        } catch { return ''; }
    }

    function formatTelemetryHtml(item) {
        const startStr = formatTimeStr(item.startTime);
        const endStr = formatTimeStr(item.endTime);
        const isDone = item.status === 'Completed';
        const isFailed = item.status === 'Failed' || item.status === 'Cancelled';
        const parts = [];

        if (isDone) {
            const dur = item.durationSecondsTaken > 0 ? ` (${item.durationSecondsTaken}s)` : '';
            if (startStr) parts.push(`<span>Started ${escapeHtml(startStr)}</span>`);
            if (endStr) parts.push(`<span>Completed ${escapeHtml(endStr)}${escapeHtml(dur)}</span>`);
            if (item.averageSpeedMBps > 0) parts.push(`<span class="telem-avg">Avg: ${escapeHtml(formatSpeed(item.averageSpeedMBps))}</span>`);
            if (item.peakSpeedMBps > 0) parts.push(`<span class="telem-peak">Peak: ${escapeHtml(formatSpeed(item.peakSpeedMBps))}</span>`);
            return parts.join('<span class="telem-sep">•</span>');
        }
        if (isFailed) {
            if (startStr) parts.push(`<span>Started ${escapeHtml(startStr)}</span>`);
            if (endStr) parts.push(`<span>Stopped ${escapeHtml(endStr)}</span>`);
            return parts.join('<span class="telem-sep">•</span>');
        }
        if (startStr) {
            parts.push(`<span>Started ${escapeHtml(startStr)}</span>`);
            if (item.peakSpeedMBps > 0) parts.push(`<span class="telem-peak">Peak: ${escapeHtml(formatSpeed(item.peakSpeedMBps))}</span>`);
            return parts.join('<span class="telem-sep">•</span>');
        }
        return '';
    }

    function cleanDisplayTitle(str) {
        if (!str) return '';
        return String(str)
            .replace(/^\(\d+\)\s*/, '')
            .replace(/\s*[-–—|•]\s*YouTube(?:\s+Music)?$/i, '')
            .replace(/\s{2,}/g, ' ')
            .trim();
    }

    function formatBytes(bytes) {
        if (!bytes || bytes <= 0) return '0 B';
        if (bytes < 1024) return bytes + ' B';
        if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
        if (bytes < 1024 * 1024 * 1024) return (bytes / (1024 * 1024)).toFixed(1) + ' MB';
        return (bytes / (1024 * 1024 * 1024)).toFixed(2) + ' GB';
    }

    function formatSpeed(mbps) {
        if (!mbps || mbps <= 0) return '0.0 MB/s';
        if (mbps >= 1000) return `${(mbps / 1024).toFixed(1)} GB/s`;
        return `${mbps.toFixed(1)} MB/s`;
    }

    function safeHttpUrl(str, fallback = '/icons/icon48.png') {
        try {
            const parsed = new URL(String(str || ''), window.location.origin);
            return (parsed.protocol === 'http:' || parsed.protocol === 'https:') ? parsed.href : fallback;
        } catch {
            return fallback;
        }
    }

    function escapeHtml(str) {
        if (!str) return '';
        return String(str)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#039;');
    }

    if (activeDownloadsContainer) {
        activeDownloadsContainer.addEventListener('click', (e) => {
            const btn = e.target.closest('[data-cancel-task]');
            if (btn) {
                const tid = btn.getAttribute('data-cancel-task');
                if (tid && typeof window.cancelSingleActiveTask === 'function') {
                    window.cancelSingleActiveTask(tid);
                }
            }
        });
        activeDownloadsContainer.addEventListener('error', (e) => {
            const img = e.target;
            if (img && img.tagName === 'IMG' && img.dataset.fallbackEmoji && !img.dataset.fallbackApplied) {
                img.dataset.fallbackApplied = '1';
                img.style.display = 'none';
                const fb = img.nextElementSibling;
                if (fb && fb.classList.contains('active-thumb-fallback')) fb.style.display = 'inline';
            }
        }, true);
    }

    startMonitoring();
})();
