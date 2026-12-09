using System.Diagnostics;
using System.Text.RegularExpressions;
using SaveZonix.Core;

namespace Zonix.Core.Engines;

public record TranscodeResult(
    bool Success,
    string OutputPath,
    long OutputSizeBytes,
    double DurationSeconds,
    string ErrorMessage = "",
    int ExitCode = 0
);

/// <summary>
/// Isolated Media Processing & FFmpeg Engine using ArgumentList execution and bidirectional stream draining.
/// </summary>
public class TranscoderEngine
{
    private static readonly Regex ValidBitrateRegex = new(@"^\d{2,4}[kKmM]$", RegexOptions.Compiled);

    public string FfmpegPath { get; }

    public TranscoderEngine()
    {
        FfmpegPath = MediaHelper.GetFfmpegPath();
    }

    public async Task<TranscodeResult> MuxVideoAndAudioAsync(
        string videoPath,
        string audioPath,
        string outputPath,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(videoPath))
            return new TranscodeResult(false, outputPath, 0, 0, $"Video file not found: {videoPath}");

        if (!File.Exists(audioPath))
            return new TranscodeResult(false, outputPath, 0, 0, $"Audio file not found: {audioPath}");

        if (string.Equals(Path.GetFullPath(videoPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFullPath(audioPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            return new TranscodeResult(false, outputPath, 0, 0, "Output path cannot match an input file path.");
        }

        EnsureParentDir(outputPath);
        var maxTime = timeout ?? TimeSpan.FromMinutes(10);
        var sw = Stopwatch.StartNew();

        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        bool isMp4 = ext is ".mp4" or ".m4v" or ".mov";

        var fastArgs = new List<string>
        {
            "-nostdin", "-i", videoPath, "-i", audioPath,
            "-c", "copy", "-map", "0:v:0", "-map", "1:a:0?"
        };
        if (isMp4)
        {
            fastArgs.Add("-movflags");
            fastArgs.Add("+faststart");
        }
        fastArgs.Add("-y");
        fastArgs.Add(outputPath);

        var res1 = await RunFfmpegArgumentsAsync(fastArgs, outputPath, maxTime, ct);
        if (res1.Success)
        {
            sw.Stop();
            return res1 with { DurationSeconds = sw.Elapsed.TotalSeconds };
        }

        var fallbackArgs = new List<string>
        {
            "-nostdin", "-i", videoPath, "-i", audioPath,
            "-c:v", "copy", "-c:a", isMp4 ? "aac" : "libopus", "-b:a", "192k",
            "-map", "0:v:0", "-map", "1:a:0?"
        };
        if (isMp4)
        {
            fallbackArgs.Add("-movflags");
            fallbackArgs.Add("+faststart");
        }
        fallbackArgs.Add("-y");
        fallbackArgs.Add(outputPath);

        var res2 = await RunFfmpegArgumentsAsync(fallbackArgs, outputPath, maxTime, ct);
        sw.Stop();
        return res2 with { DurationSeconds = sw.Elapsed.TotalSeconds };
    }

    public async Task<TranscodeResult> ExtractAudioAsync(
        string inputVideoPath,
        string outputAudioPath,
        string format = "mp3",
        string bitrate = "320k",
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputVideoPath))
            return new TranscodeResult(false, outputAudioPath, 0, 0, $"Input video not found: {inputVideoPath}");

        if (string.Equals(Path.GetFullPath(inputVideoPath), Path.GetFullPath(outputAudioPath), StringComparison.OrdinalIgnoreCase))
            return new TranscodeResult(false, outputAudioPath, 0, 0, "Output path cannot match input file path.");

        EnsureParentDir(outputAudioPath);
        string safeBitrate = ValidBitrateRegex.IsMatch(bitrate?.Trim() ?? "") ? bitrate!.Trim() : "320k";
        var maxTime = timeout ?? TimeSpan.FromMinutes(5);

        var args = new List<string> { "-nostdin", "-i", inputVideoPath, "-vn" };
        switch (format.ToLowerInvariant())
        {
            case "flac":
                args.AddRange(new[] { "-c:a", "flac" });
                break;
            case "wav":
                args.AddRange(new[] { "-c:a", "pcm_s16le" });
                break;
            case "aac":
            case "m4a":
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "256k" });
                break;
            default:
                args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", safeBitrate });
                break;
        }
        args.AddRange(new[] { "-y", outputAudioPath });

        return await RunFfmpegArgumentsAsync(args, outputAudioPath, maxTime, ct);
    }

    public async Task<TranscodeResult> FaststartRepairAsync(
        string inputPath,
        string outputPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputPath))
            return new TranscodeResult(false, outputPath, 0, 0, "Input media file not found.");

        if (string.Equals(Path.GetFullPath(inputPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            return new TranscodeResult(false, outputPath, 0, 0, "Faststart output path cannot equal input path.");

        EnsureParentDir(outputPath);
        var args = new[] { "-nostdin", "-i", inputPath, "-c", "copy", "-movflags", "+faststart", "-y", outputPath };
        return await RunFfmpegArgumentsAsync(args, outputPath, TimeSpan.FromMinutes(3), ct);
    }

    public async Task<TranscodeResult> OptimizeForAppleDeviceAsync(
        string inputVideoPath,
        string outputMp4Path,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputVideoPath))
            return new TranscodeResult(false, outputMp4Path, 0, 0, "Input video file not found.");

        if (string.Equals(Path.GetFullPath(inputVideoPath), Path.GetFullPath(outputMp4Path), StringComparison.OrdinalIgnoreCase))
            return new TranscodeResult(false, outputMp4Path, 0, 0, "Output path cannot equal input path.");

        EnsureParentDir(outputMp4Path);
        var args = new[]
        {
            "-nostdin", "-i", inputVideoPath,
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "22",
            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-y", outputMp4Path
        };
        return await RunFfmpegArgumentsAsync(args, outputMp4Path, TimeSpan.FromMinutes(10), ct);
    }

    private async Task<TranscodeResult> RunFfmpegArgumentsAsync(
        IReadOnlyList<string> args,
        string outputPath,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (ok, exitCode, _, stdErr, _) = await MediaHelper.RunProcessAsync(FfmpegPath, args, timeout, ct);
        sw.Stop();

        if (ok && File.Exists(outputPath))
        {
            long size = new FileInfo(outputPath).Length;
            if (size > 1024)
            {
                return new TranscodeResult(true, outputPath, size, sw.Elapsed.TotalSeconds, "", exitCode);
            }
        }

        return new TranscodeResult(
            Success: false,
            OutputPath: outputPath,
            OutputSizeBytes: 0,
            DurationSeconds: sw.Elapsed.TotalSeconds,
            ErrorMessage: string.IsNullOrWhiteSpace(stdErr) ? $"FFmpeg failed with exit code {exitCode}" : stdErr,
            ExitCode: exitCode);
    }

    private static void EnsureParentDir(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }
}
