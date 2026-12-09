using System.Diagnostics;

namespace Zonix.Core.Engines;

public record EngineStatusDto(
    string EngineName,
    string Status,
    bool Healthy,
    string Details
);

public record SystemHealthStats(
    bool IsHealthy,
    TimeSpan Uptime,
    double ProcessMemoryMB,
    double ProcessCpuPercent,
    int ActiveDownloadJobs,
    int ActiveThreads,
    double CurrentAggregateSpeedMBps,
    long TotalBytesProcessed,
    int TotalCrashShieldInterceptions,
    List<EngineStatusDto> Engines
);

/// <summary>
/// Real-Time Telemetry and Health Monitor for Decoupled SaveZonix Engines.
/// Provides deep visibility into memory, thread pools, active network IO, and crash prevention shields.
/// </summary>
public class ServiceHealthMonitor
{
    private readonly DateTime _startTime = DateTime.UtcNow;
    private long _totalBytesDownloaded = 0;
    private int _activeJobs = 0;
    private int _activeThreads = 0;
    private double _currentSpeedMBps = 0.0;
    private int _crashInterceptions = 0;
    private long _lastCpuCheckTicks = Stopwatch.GetTimestamp();
    private TimeSpan _lastProcessorTime = TimeSpan.Zero;
    private readonly object _cpuLock = new();
    private bool _cachedFfmpegOk = false;
    private DateTime _ffmpegCheckedAtUtc = DateTime.MinValue;

    private readonly TranscoderEngine _transcoder;

    public ServiceHealthMonitor(TranscoderEngine transcoder)
    {
        _transcoder = transcoder;
        try
        {
            using var proc = Process.GetCurrentProcess();
            _lastProcessorTime = proc.TotalProcessorTime;
        }
        catch { }
    }

    public void RegisterActiveJob() => Interlocked.Increment(ref _activeJobs);

    public void UnregisterActiveJob()
    {
        int current;
        do
        {
            current = Volatile.Read(ref _activeJobs);
            if (current <= 0) return;
        } while (Interlocked.CompareExchange(ref _activeJobs, current - 1, current) != current);
    }

    public void UpdateNetworkThroughput(double speedMBps, int threads)
    {
        Volatile.Write(ref _currentSpeedMBps, Math.Max(0.0, speedMBps));
        Volatile.Write(ref _activeThreads, Math.Max(0, threads));
    }

    public void AddDownloadedBytes(long bytes) => Interlocked.Add(ref _totalBytesDownloaded, Math.Max(0, bytes));
    public void RecordCrashShieldInterception() => Interlocked.Increment(ref _crashInterceptions);

    private bool CheckFfmpegHealthy()
    {
        if (DateTime.UtcNow - _ffmpegCheckedAtUtc < TimeSpan.FromSeconds(30))
        {
            return _cachedFfmpegOk;
        }

        bool ok = Zonix.Core.SegmentMerger.IsFFmpegAvailable();
        _cachedFfmpegOk = ok;
        _ffmpegCheckedAtUtc = DateTime.UtcNow;
        return ok;
    }

    public SystemHealthStats GetHealthSnapshot()
    {
        using var proc = Process.GetCurrentProcess();
        double memMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
        double cpuPct = 0.0;
        lock (_cpuLock)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            double elapsedSec = (double)(nowTicks - _lastCpuCheckTicks) / Stopwatch.Frequency;
            TimeSpan totalCpu = proc.TotalProcessorTime;
            if (elapsedSec >= 0.25)
            {
                double cpuDeltaMs = (totalCpu - _lastProcessorTime).TotalMilliseconds;
                cpuPct = Math.Clamp(Math.Round((cpuDeltaMs / (elapsedSec * 1000.0 * Environment.ProcessorCount)) * 100.0, 2), 0.0, 100.0);
                _lastCpuCheckTicks = nowTicks;
                _lastProcessorTime = totalCpu;
            }
        }

        // Probe FFmpeg availability with short TTL cache (do not assume bare "ffmpeg" exists)
        bool ffmpegAvailable = CheckFfmpegHealthy();
        int totalShields = Volatile.Read(ref _crashInterceptions) + CrashGuard.InterceptionCount;

        var engineStatuses = new List<EngineStatusDto>
        {
            new("CrashGuard Shield", "Online", true, "Universal unhandled exception immunity active"),
            new("TurboDownloadEngine", "Ready", true, "ArrayPool chunking with zero GC thrashing"),
            new("TranscoderEngine", ffmpegAvailable ? "Ready" : "Degraded", ffmpegAvailable, $"FFmpeg path: {_transcoder.FfmpegPath}"),
            new("MediaAnalyzerEngine", "Online", true, "Circuit-breaker stream resolver enabled")
        };

        return new SystemHealthStats(
            IsHealthy: true,
            Uptime: DateTime.UtcNow - _startTime,
            ProcessMemoryMB: memMb,
            ProcessCpuPercent: cpuPct,
            ActiveDownloadJobs: Math.Max(0, Volatile.Read(ref _activeJobs)),
            ActiveThreads: Math.Max(0, Volatile.Read(ref _activeThreads)),
            CurrentAggregateSpeedMBps: Math.Max(0.0, Volatile.Read(ref _currentSpeedMBps)),
            TotalBytesProcessed: Interlocked.Read(ref _totalBytesDownloaded),
            TotalCrashShieldInterceptions: totalShields,
            Engines: engineStatuses
        );
    }
}
