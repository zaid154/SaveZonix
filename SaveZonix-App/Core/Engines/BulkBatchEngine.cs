using System.Collections.Concurrent;

namespace Zonix.Core.Engines;

public record BulkItemProgress(
    string ItemId,
    string Url,
    string Title,
    string Status,
    double Percentage,
    string? ErrorMessage = null,
    string? OutputFilePath = null
);

public record BulkBatchStatus(
    string BatchId,
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    int InProgressItems,
    bool IsCompleted,
    List<BulkItemProgress> Items
);

/// <summary>
/// Universal Bulk Multi-URL Batch Downloader Engine.
/// Allows downloading 10-100+ separate URLs concurrently with per-item isolation,
/// automatic queue management, and comprehensive error resiliency.
/// </summary>
public class BulkBatchEngine
{
    private readonly ConcurrentDictionary<string, BulkBatchStatus> _batches = new();
    private readonly ConcurrentDictionary<string, object> _batchLocks = new();
    private readonly ConcurrentDictionary<string, DateTime> _batchCreatedUtc = new();
    private readonly object _filePathLock = new();
    private readonly MediaAnalyzerEngine _analyzer;
    private readonly TurboDownloadEngine _downloader;
    private readonly TranscoderEngine _transcoder;
    private readonly M3U8Parser _m3u8Parser;
    private readonly ServiceHealthMonitor _monitor;

    public BulkBatchEngine(
        MediaAnalyzerEngine analyzer,
        TurboDownloadEngine downloader,
        TranscoderEngine transcoder,
        M3U8Parser m3u8Parser,
        ServiceHealthMonitor monitor)
    {
        _analyzer = analyzer;
        _downloader = downloader;
        _transcoder = transcoder;
        _m3u8Parser = m3u8Parser;
        _monitor = monitor;
    }

    public string CreateBatch(IEnumerable<string> urls)
    {
        PruneExpiredBatches();

        string batchId = Guid.NewGuid().ToString("N")[..8];
        var cleanUrls = (urls ?? Enumerable.Empty<string>())
            .Select(u => (u ?? string.Empty).Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u) &&
                        StreamSecurityHelper.IsSafePublicDownloadUrl(u, out _, allowBareYouTubeId: true))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = cleanUrls.Select((u, idx) => new BulkItemProgress(
            ItemId: $"{batchId}_{idx + 1}",
            Url: u,
            Title: $"Queued Item #{idx + 1}",
            Status: "Queued",
            Percentage: 0
        )).ToList();

        var status = new BulkBatchStatus(
            BatchId: batchId,
            TotalItems: items.Count,
            CompletedItems: 0,
            FailedItems: 0,
            InProgressItems: 0,
            IsCompleted: false,
            Items: items
        );

        _batchLocks[batchId] = new object();
        _batchCreatedUtc[batchId] = DateTime.UtcNow;
        _batches[batchId] = status;
        return batchId;
    }

    public BulkBatchStatus? GetBatchStatus(string batchId)
    {
        _batches.TryGetValue(batchId, out var status);
        return status;
    }

    /// <summary>
    /// Executes the batch with bounded concurrency (1-16 simultaneous downloads).
    /// </summary>
    public void StartBatchBackground(string batchId, string downloadDir, int maxConcurrency = 3)
    {
        if (!_batches.TryGetValue(batchId, out var batch)) return;
        int boundedConcurrency = Math.Clamp(maxConcurrency, 1, 16);
        Directory.CreateDirectory(downloadDir);

        CrashGuard.RunBackground(async () =>
        {
            using var semaphore = new SemaphoreSlim(boundedConcurrency, boundedConcurrency);
            var tasks = batch.Items.Select(async item =>
            {
                await semaphore.WaitAsync();
                _monitor.RegisterActiveJob();
                string tempDir = Path.Combine(Path.GetTempPath(), "Zonix_Bulk", item.ItemId);
                try
                {
                    UpdateItem(batchId, item.ItemId, status: "Analyzing", pct: 10);

                    // 1. Analyze media stream
                    var meta = await _analyzer.AnalyzeUrlAsync(item.Url);
                    if (!meta.Success)
                    {
                        UpdateItem(batchId, item.ItemId, status: "Failed", pct: 0, error: meta.ErrorMessage);
                        return;
                    }

                    // 2. Select stream (prefer muxed/video; fall back cleanly to audio)
                    var stream = meta.VideoStreams.FirstOrDefault() ?? meta.AudioStreams.FirstOrDefault();
                    if (stream == null || string.IsNullOrEmpty(stream.Url))
                    {
                        UpdateItem(batchId, item.ItemId, status: "Failed", pct: 0, error: "No downloadable streams found.");
                        return;
                    }

                    string safeTitle = SaveZonix.Core.MediaHelper.SanitizeFileName(meta.Title);
                    if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = $"Media_{item.ItemId}";
                    string ext = string.IsNullOrWhiteSpace(stream.Container) || stream.Container.Equals("m3u8", StringComparison.OrdinalIgnoreCase)
                        ? ".mp4"
                        : "." + stream.Container.TrimStart('.').ToLowerInvariant();
                    if (stream.HasVideo && !stream.HasAudio && meta.AudioStreams.Count > 0)
                    {
                        ext = ".mp4";
                    }

                    string outPath;
                    lock (_filePathLock)
                    {
                        outPath = SaveZonix.Core.MediaHelper.GetAvailableUniqueFilePath(downloadDir, $"{safeTitle}{ext}");
                        using (File.Create(outPath)) { }
                    }

                    UpdateItem(batchId, item.ItemId, title: meta.Title, status: "Downloading", pct: 25);

                    bool ok;
                    Directory.CreateDirectory(tempDir);

                    if (stream.Container.Equals("m3u8", StringComparison.OrdinalIgnoreCase) ||
                        stream.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        var hlsAnalysis = await _m3u8Parser.ParseAsync(stream.Url);
                        if (!hlsAnalysis.Success || hlsAnalysis.SegmentUrls.Count == 0)
                        {
                            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                            UpdateItem(batchId, item.ItemId, status: "Failed", pct: 0, error: "Unable to resolve HLS segments.");
                            return;
                        }
                        var dl = new ParallelDownloader();
                        var segs = await dl.DownloadSegmentsAsync(hlsAnalysis.SegmentUrls, tempDir, maxConcurrency: 16);
                        ok = await SegmentMerger.MergeSegmentsAsync(segs, outPath, tempDir, cleanUpTemp: true);
                    }
                    else if (stream.HasVideo && !stream.HasAudio && meta.AudioStreams.FirstOrDefault(a => !string.IsNullOrEmpty(a.Url)) is { } audioStream)
                    {
                        string vTemp = Path.Combine(tempDir, $"v.{stream.Container}");
                        string aTemp = Path.Combine(tempDir, $"a.{audioStream.Container}");
                        bool vOk = await _downloader.DownloadParallelFileAsync(stream.Url, vTemp, Path.Combine(tempDir, "vchunks"), stream.SizeBytes, requestedConcurrency: 8);
                        bool aOk = vOk && await _downloader.DownloadParallelFileAsync(audioStream.Url, aTemp, Path.Combine(tempDir, "achunks"), audioStream.SizeBytes, requestedConcurrency: 4);
                        if (vOk && aOk)
                        {
                            var muxRes = await _transcoder.MuxVideoAndAudioAsync(vTemp, aTemp, outPath);
                            ok = muxRes.Success;
                        }
                        else
                        {
                            ok = false;
                        }
                    }
                    else
                    {
                        ok = await _downloader.DownloadParallelFileAsync(
                            stream.Url,
                            outPath,
                            tempDir,
                            stream.SizeBytes,
                            requestedConcurrency: 16
                        );
                    }

                    if (ok && File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
                    {
                        UpdateItem(batchId, item.ItemId, status: "Completed", pct: 100, outPath: outPath);
                        _monitor.AddDownloadedBytes(new FileInfo(outPath).Length);
                    }
                    else
                    {
                        try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                        UpdateItem(batchId, item.ItemId, status: "Failed", pct: 0, error: "Download or chunk assembly failed.");
                    }
                }
                catch (Exception ex)
                {
                    CrashGuard.LogCrashEvent($"BulkItem_{item.ItemId}", ex);
                    UpdateItem(batchId, item.ItemId, status: "Failed", pct: 0, error: ex.Message);
                }
                finally
                {
                    try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
                    _monitor.UnregisterActiveJob();
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            var batchLock = _batchLocks.GetOrAdd(batchId, _ => new object());
            lock (batchLock)
            {
                if (_batches.TryGetValue(batchId, out var current))
                {
                    _batches[batchId] = current with { IsCompleted = true };
                }
            }
        }, $"BulkBatch_{batchId}");
    }

    private void PruneExpiredBatches()
    {
        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var kv in _batchCreatedUtc)
        {
            if (kv.Value < cutoff && _batches.TryGetValue(kv.Key, out var st) && st.IsCompleted)
            {
                _batches.TryRemove(kv.Key, out _);
                _batchLocks.TryRemove(kv.Key, out _);
                _batchCreatedUtc.TryRemove(kv.Key, out _);
            }
        }
    }

    private void UpdateItem(
        string batchId,
        string itemId,
        string? title = null,
        string? status = null,
        double? pct = null,
        string? error = null,
        string? outPath = null)
    {
        var batchLock = _batchLocks.GetOrAdd(batchId, _ => new object());
        lock (batchLock)
        {
            if (!_batches.TryGetValue(batchId, out var current)) return;

            var updatedItems = current.Items.Select(i =>
            {
                if (i.ItemId != itemId) return i;
                return i with
                {
                    Title = title ?? i.Title,
                    Status = status ?? i.Status,
                    Percentage = pct ?? i.Percentage,
                    ErrorMessage = error ?? i.ErrorMessage,
                    OutputFilePath = outPath ?? i.OutputFilePath
                };
            }).ToList();

            int completed = updatedItems.Count(i => i.Status == "Completed");
            int failed = updatedItems.Count(i => i.Status == "Failed");
            int inProg = updatedItems.Count(i => i.Status is "Downloading" or "Analyzing");

            _batches[batchId] = current with
            {
                CompletedItems = completed,
                FailedItems = failed,
                InProgressItems = inProg,
                Items = updatedItems
            };
        }
    }
}
