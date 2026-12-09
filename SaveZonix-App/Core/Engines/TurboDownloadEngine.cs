using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace Zonix.Core.Engines;

public record TurboChunk(
    int Index,
    long StartByte,
    long EndByte,
    string TempFilePath,
    long DownloadedBytes = 0,
    bool IsCompleted = false
);

public record TurboDownloadProgress(
    string TaskId,
    double Percentage,
    double SpeedMBps,
    double PeakSpeedMBps,
    long DownloadedBytes,
    long TotalBytes,
    int ActiveThreads,
    TimeSpan Elapsed,
    TimeSpan EstimatedTimeRemaining,
    string Status
);

/// <summary>
/// Next-Generation Turbo Multi-Threaded Parallel Download Engine.
/// Features ArrayPool zero-allocation memory buffers, adaptive connection slicing,
/// per-chunk resilient retries, and high-throughput byte-range streaming.
/// </summary>
public class TurboDownloadEngine : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private const int BufferSize = 128 * 1024; // 128 KB buffer for optimal TCP pipe throughput
    private const int MaxChunkRetries = 5;
    private static readonly TimeSpan ChunkReadTimeout = TimeSpan.FromSeconds(45);

    public TurboDownloadEngine(HttpClient? httpClient = null)
    {
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromHours(2));
            _ownsHttpClient = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static void AttachDefaultHeaders(HttpRequestMessage req, Uri uri)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        if (!req.Headers.Contains("Cookie"))
        {
            string? cookie = CookieVaultEngine.DefaultInstance?.GetCookieHeaderForUri(uri);
            if (!string.IsNullOrEmpty(cookie))
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
        }
    }

    /// <summary>
    /// Downloads a direct media file using multi-connection byte-range parallel chunking.
    /// Employs pooled memory buffers, per-read timeouts, and strict byte verification.
    /// </summary>
    public async Task<bool> DownloadParallelFileAsync(
        string url,
        string destinationFilePath,
        string tempDirectory,
        long totalContentLength = 0,
        int requestedConcurrency = 16,
        IProgress<TurboDownloadProgress>? progress = null,
        string taskId = "",
        CancellationToken ct = default)
    {
        if (!StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var targetUri))
        {
            return false;
        }

        if (!Directory.Exists(tempDirectory)) Directory.CreateDirectory(tempDirectory);

        // 1. Always verify remote byte-range support and content length
        bool supportsRange = false;
        long totalBytes = totalContentLength;

        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, targetUri);
            AttachDefaultHeaders(headReq, targetUri);
            using var headResp = await _httpClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);

            if (headResp.IsSuccessStatusCode)
            {
                if (totalBytes <= 0)
                    totalBytes = headResp.Content.Headers.ContentLength ?? 0;
                supportsRange = headResp.Headers.AcceptRanges.Contains("bytes") || headResp.Content.Headers.ContentRange != null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (!supportsRange || totalBytes <= 0)
        {
            try
            {
                using var rangeProbe = new HttpRequestMessage(HttpMethod.Get, targetUri);
                rangeProbe.Headers.Range = new RangeHeaderValue(0, 1);
                AttachDefaultHeaders(rangeProbe, targetUri);
                using var probeResp = await _httpClient.SendAsync(rangeProbe, HttpCompletionOption.ResponseHeadersRead, ct);

                if (probeResp.StatusCode == HttpStatusCode.PartialContent)
                {
                    supportsRange = true;
                    if (totalBytes <= 0)
                        totalBytes = probeResp.Content.Headers.ContentRange?.Length ?? 0;
                }
                else if (probeResp.IsSuccessStatusCode && totalBytes <= 0)
                {
                    totalBytes = probeResp.Content.Headers.ContentLength ?? 0;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 2. Single-stream fallback if server does not support byte ranges or file size is tiny (< 2 MB)
        if (!supportsRange || totalBytes < 2 * 1024 * 1024)
        {
            return await DownloadSingleStreamAsync(targetUri, destinationFilePath, totalBytes, progress, taskId, ct);
        }

        // 3. Dynamic adaptive slicing: compute optimal chunk count capped by requestedConcurrency
        int optimalConcurrency = CalculateOptimalConcurrency(totalBytes, requestedConcurrency);
        long chunkSize = totalBytes / optimalConcurrency;
        var chunks = new List<TurboChunk>(optimalConcurrency);

        for (int i = 0; i < optimalConcurrency; i++)
        {
            long start = i * chunkSize;
            long end = (i == optimalConcurrency - 1) ? totalBytes - 1 : (start + chunkSize - 1);
            string chunkFile = Path.Combine(tempDirectory, $"turbo_chunk_{i:D4}_{Guid.NewGuid():N}.part");
            chunks.Add(new TurboChunk(i, start, end, chunkFile));
        }

        // 4. Thread-safe progress tracking
        long totalDownloadedBytes = 0;
        int activeThreads = 0;
        double peakSpeedMBps = 0.0;
        var sw = Stopwatch.StartNew();

        var sampleQueue = new Queue<(long Ticks, long Bytes)>();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var progressLoop = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync(progressCts.Token))
                {
                    if (progressCts.Token.IsCancellationRequested) break;

                    long nowTicks = Stopwatch.GetTimestamp();
                    long currentBytes = Math.Max(0, Interlocked.Read(ref totalDownloadedBytes));

                    sampleQueue.Enqueue((nowTicks, currentBytes));
                    long maxAgeTicks = (long)(3.0 * Stopwatch.Frequency);
                    while (sampleQueue.Count > 3 && (nowTicks - sampleQueue.Peek().Ticks) > maxAgeTicks)
                    {
                        sampleQueue.Dequeue();
                    }

                    double curSpeedMBps = 0.0;
                    if (sampleQueue.Count >= 2)
                    {
                        var oldest = sampleQueue.Peek();
                        double elapsedSec = (double)(nowTicks - oldest.Ticks) / Stopwatch.Frequency;
                        if (elapsedSec > 0.1)
                        {
                            curSpeedMBps = Math.Max(0.0, Math.Round((currentBytes - oldest.Bytes) / (1024.0 * 1024.0) / elapsedSec, 2));
                        }
                    }

                    if (curSpeedMBps > peakSpeedMBps) peakSpeedMBps = curSpeedMBps;

                    double pct = totalBytes > 0 ? Math.Min(100.0, Math.Round((double)currentBytes / totalBytes * 100.0, 1)) : 0.0;
                    TimeSpan eta = (curSpeedMBps > 0.05 && totalBytes > currentBytes)
                        ? TimeSpan.FromSeconds((totalBytes - currentBytes) / (curSpeedMBps * 1024.0 * 1024.0))
                        : TimeSpan.Zero;

                    progress?.Report(new TurboDownloadProgress(
                        TaskId: taskId,
                        Percentage: pct,
                        SpeedMBps: curSpeedMBps,
                        PeakSpeedMBps: peakSpeedMBps,
                        DownloadedBytes: currentBytes,
                        TotalBytes: totalBytes,
                        ActiveThreads: Volatile.Read(ref activeThreads),
                        Elapsed: sw.Elapsed,
                        EstimatedTimeRemaining: eta,
                        Status: $"Turbo Slicing ({optimalConcurrency} Chunks active)..."
                    ));
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        // 5. Parallel download execution with Semaphore throttling & guaranteed cleanup
        using var semaphore = new SemaphoreSlim(optimalConcurrency, optimalConcurrency);
        bool[] results;
        try
        {
            var chunkTasks = chunks.Select(async chunk =>
            {
                await semaphore.WaitAsync(ct);
                Interlocked.Increment(ref activeThreads);
                try
                {
                    return await DownloadChunkWithRetryAsync(targetUri, totalBytes, chunk, b => Interlocked.Add(ref totalDownloadedBytes, b), ct);
                }
                finally
                {
                    Interlocked.Decrement(ref activeThreads);
                    semaphore.Release();
                }
            });

            results = await Task.WhenAll(chunkTasks);
        }
        catch
        {
            CleanupChunks(chunks);
            throw;
        }
        finally
        {
            progressCts.Cancel();
            try { await progressLoop; } catch { }
        }

        if (results.Any(r => !r))
        {
            CleanupChunks(chunks);
            return false;
        }

        // 6. Assemble chunks into the target destination file with high-speed sequential streaming
        progress?.Report(new TurboDownloadProgress(
            TaskId: taskId,
            Percentage: 99.5,
            SpeedMBps: 0,
            PeakSpeedMBps: peakSpeedMBps,
            DownloadedBytes: totalBytes,
            TotalBytes: totalBytes,
            ActiveThreads: 0,
            Elapsed: sw.Elapsed,
            EstimatedTimeRemaining: TimeSpan.Zero,
            Status: "Assembling Chunks into Video Container..."
        ));

        await AssembleChunksAsync(chunks, destinationFilePath, ct);

        sw.Stop();
        progress?.Report(new TurboDownloadProgress(
            TaskId: taskId,
            Percentage: 100.0,
            SpeedMBps: 0,
            PeakSpeedMBps: peakSpeedMBps,
            DownloadedBytes: totalBytes,
            TotalBytes: totalBytes,
            ActiveThreads: 0,
            Elapsed: sw.Elapsed,
            EstimatedTimeRemaining: TimeSpan.Zero,
            Status: "Completed"
        ));

        return File.Exists(destinationFilePath) && new FileInfo(destinationFilePath).Length == totalBytes;
    }

    private static void CleanupChunks(IEnumerable<TurboChunk> chunks)
    {
        foreach (var c in chunks)
        {
            try { if (File.Exists(c.TempFilePath)) File.Delete(c.TempFilePath); } catch { }
        }
    }

    private async Task<bool> DownloadChunkWithRetryAsync(
        Uri targetUri,
        long totalFileBytes,
        TurboChunk chunk,
        Action<long> onBytesRead,
        CancellationToken ct)
    {
        long expectedLength = (chunk.EndByte - chunk.StartByte) + 1;

        for (int attempt = 1; attempt <= MaxChunkRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            long attemptDownloaded = 0;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
                req.Headers.Range = new RangeHeaderValue(chunk.StartByte, chunk.EndByte);
                AttachDefaultHeaders(req, targetUri);

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(ChunkReadTimeout);
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);

                bool fullSingleChunkOk = chunk.StartByte == 0 && expectedLength == totalFileBytes && resp.IsSuccessStatusCode;
                if (resp.StatusCode != HttpStatusCode.PartialContent && !fullSingleChunkOk)
                {
                    throw new HttpRequestException($"Expected 206 PartialContent for chunk #{chunk.Index}, got {(int)resp.StatusCode} ({resp.StatusCode}).");
                }

                if (resp.StatusCode == HttpStatusCode.PartialContent &&
                    resp.Content.Headers.ContentRange is { HasRange: true } contentRange &&
                    contentRange.From.HasValue &&
                    contentRange.From.Value != chunk.StartByte)
                {
                    throw new InvalidDataException($"Content-Range offset mismatch for chunk #{chunk.Index}: expected {chunk.StartByte}, got {contentRange.From.Value}.");
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(
                    chunk.TempFilePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    FileOptions.SequentialScan | FileOptions.Asynchronous);

                byte[] poolBuffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    while (attemptDownloaded < expectedLength)
                    {
                        int toRead = (int)Math.Min(BufferSize, expectedLength - attemptDownloaded);
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(ChunkReadTimeout);

                        int bytesRead = await stream.ReadAsync(poolBuffer.AsMemory(0, toRead), readCts.Token);
                        if (bytesRead <= 0) break;

                        await fileStream.WriteAsync(poolBuffer.AsMemory(0, bytesRead), ct);
                        attemptDownloaded += bytesRead;
                        onBytesRead(bytesRead);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(poolBuffer);
                }

                if (attemptDownloaded == expectedLength)
                {
                    return true;
                }

                throw new IOException($"Chunk #{chunk.Index} truncated: received {attemptDownloaded} of {expectedLength} bytes.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (attemptDownloaded > 0) onBytesRead(-attemptDownloaded);
                throw;
            }
            catch (Exception ex)
            {
                if (attemptDownloaded > 0) onBytesRead(-attemptDownloaded);
                if (attempt == MaxChunkRetries)
                {
                    Console.WriteLine($"[TurboDownloadEngine] Chunk #{chunk.Index} failed permanently: {ex.Message}");
                    return false;
                }
                int jitterMs = Random.Shared.Next(200, 800) * attempt;
                await Task.Delay(jitterMs, ct);
            }
        }
        return false;
    }

    private static async Task AssembleChunksAsync(List<TurboChunk> chunks, string destinationPath, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var outStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BufferSize * 2,
            FileOptions.SequentialScan | FileOptions.Asynchronous);

        byte[] poolBuffer = ArrayPool<byte>.Shared.Rent(BufferSize * 2);
        try
        {
            foreach (var chunk in chunks.OrderBy(c => c.Index))
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(chunk.TempFilePath))
                {
                    throw new FileNotFoundException($"Missing chunk #{chunk.Index} during assembly.", chunk.TempFilePath);
                }

                await using (var inStream = new FileStream(
                    chunk.TempFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    BufferSize * 2,
                    FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    int bytesRead;
                    while ((bytesRead = await inStream.ReadAsync(poolBuffer.AsMemory(0, poolBuffer.Length), ct)) > 0)
                    {
                        await outStream.WriteAsync(poolBuffer.AsMemory(0, bytesRead), ct);
                    }
                }

                try { File.Delete(chunk.TempFilePath); } catch { }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(poolBuffer);
        }
    }

    private async Task<bool> DownloadSingleStreamAsync(
        Uri targetUri,
        string destinationFilePath,
        long totalBytes,
        IProgress<TurboDownloadProgress>? progress,
        string taskId,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
        AttachDefaultHeaders(req, targetUri);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(ChunkReadTimeout);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
        resp.EnsureSuccessStatusCode();

        long confirmedTotal = resp.Content.Headers.ContentLength ?? totalBytes;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);

        string? dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long downloaded = 0;
        var sw = Stopwatch.StartNew();
        long lastReportTicks = 0;
        long reportIntervalTicks = (long)(0.2 * Stopwatch.Frequency);
        bool completedOk = false;

        try
        {
            await using var fileStream = new FileStream(
                destinationFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(ChunkReadTimeout);
                int read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), readCts.Token);
                if (read <= 0) break;

                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;

                long nowTicks = Stopwatch.GetTimestamp();
                if (nowTicks - lastReportTicks >= reportIntervalTicks)
                {
                    lastReportTicks = nowTicks;
                    double sec = sw.Elapsed.TotalSeconds;
                    double speedMBps = sec > 0.1 ? Math.Round((downloaded / (1024.0 * 1024.0)) / sec, 2) : 0;
                    double pct = confirmedTotal > 0 ? Math.Min(100.0, Math.Round((double)downloaded / confirmedTotal * 100.0, 1)) : 0;

                    progress?.Report(new TurboDownloadProgress(
                        TaskId: taskId,
                        Percentage: pct,
                        SpeedMBps: speedMBps,
                        PeakSpeedMBps: speedMBps,
                        DownloadedBytes: downloaded,
                        TotalBytes: confirmedTotal,
                        ActiveThreads: 1,
                        Elapsed: sw.Elapsed,
                        EstimatedTimeRemaining: TimeSpan.Zero,
                        Status: "Single-Stream Direct Download..."
                    ));
                }
            }

            if (confirmedTotal > 0 && downloaded != confirmedTotal)
            {
                return false;
            }

            completedOk = downloaded > 0;
            return completedOk;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!completedOk)
            {
                try { if (File.Exists(destinationFilePath)) File.Delete(destinationFilePath); } catch { }
            }
        }
    }

    private static int CalculateOptimalConcurrency(long totalBytes, int requested)
    {
        int maxAllowed = Math.Clamp(requested, 1, 128);
        int suggested = totalBytes switch
        {
            <= 10L * 1024 * 1024 => 8,
            <= 50L * 1024 * 1024 => 16,
            <= 500L * 1024 * 1024 => 32,
            <= 2L * 1024 * 1024 * 1024 => 48,
            _ => 64
        };
        return Math.Clamp(Math.Min(suggested, maxAllowed), 1, maxAllowed);
    }
}
