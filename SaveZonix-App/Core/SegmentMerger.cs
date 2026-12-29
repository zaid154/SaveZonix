using System.Diagnostics;

namespace Zonix.Core;

public class SegmentMerger
{
    public static async Task<bool> MergeSegmentsAsync(
        List<SegmentItem> segments,
        string outputFilePath,
        string tempDirectory,
        bool cleanUpTemp = true,
        CancellationToken cancellationToken = default)
    {
        var outputDir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        try
        {
            // Only merge segments that exist and have non-zero size
            var validSegments = segments
                .Where(s => File.Exists(s.LocalTempPath) && new FileInfo(s.LocalTempPath).Length > 0)
                .OrderBy(s => s.Index)
                .ToList();

            long actualTotalBytes = validSegments.Sum(s => new FileInfo(s.LocalTempPath).Length);
            Console.WriteLine($"[SegmentMerger] Merging {validSegments.Count}/{segments.Count} valid segments, total: {actualTotalBytes} bytes");

            if (validSegments.Count == 0 || validSegments.Count != segments.Count)
            {
                Console.WriteLine($"[SegmentMerger] Aborting merge: missing {segments.Count - validSegments.Count} segments.");
                return false;
            }

            string targetExt = Path.GetExtension(outputFilePath).ToLowerInvariant();
            bool isTsFormat = validSegments.Any(s => s.LocalTempPath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase));
            if (!isTsFormat && File.Exists(validSegments[0].LocalTempPath))
            {
                try
                {
                    using var fs = File.OpenRead(validSegments[0].LocalTempPath);
                    byte[] checkBuf = new byte[1024];
                    int r = fs.Read(checkBuf, 0, checkBuf.Length);
                    for (int off = 0; off + 376 < r; off++)
                    {
                        if (checkBuf[off] == 0x47 && checkBuf[off + 188] == 0x47 && checkBuf[off + 376] == 0x47)
                        {
                            isTsFormat = true;
                            break;
                        }
                    }
                }
                catch { }
            }

            if (validSegments.Count == 1)
            {
                string singleSrcExt = Path.GetExtension(validSegments[0].LocalTempPath).ToLowerInvariant();
                bool containerCompatible = !isTsFormat &&
                    (string.IsNullOrEmpty(singleSrcExt) || singleSrcExt == targetExt ||
                     (singleSrcExt == ".part" && (targetExt == ".mp4" || targetExt == ".m4a" || targetExt == ".webm" || targetExt == ".mp3")));
                if (containerCompatible)
                {
                    File.Copy(validSegments[0].LocalTempPath, outputFilePath, true);
                    return File.Exists(outputFilePath) && new FileInfo(outputFilePath).Length > 0;
                }
            }

            bool ffmpegAvailable = IsFFmpegAvailable();
            bool isByteRangeChunks = validSegments.Any(s => s.LocalTempPath.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || s.RangeEnd > 0);

            if (isByteRangeChunks)
            {
                await DirectBinaryMergeAsync(validSegments, outputFilePath, cancellationToken);
                return File.Exists(outputFilePath) && new FileInfo(outputFilePath).Length > 0;
            }

            // For HLS streams (both MPEG-TS and fMP4 / m4s):
            // Sequentially binary-concatenate chunks before single-input FFmpeg remux.
            string rawConcatFile = isTsFormat
                ? Path.Combine(tempDirectory, "raw_concat.ts")
                : Path.Combine(tempDirectory, "raw_concat.mp4");

            Directory.CreateDirectory(tempDirectory);
            await DirectBinaryMergeAsync(validSegments, rawConcatFile, cancellationToken);

            if (!File.Exists(rawConcatFile) || new FileInfo(rawConcatFile).Length == 0)
            {
                return false;
            }

            if (ffmpegAvailable && (targetExt == ".mp4" || targetExt == ".m4v" || isTsFormat))
            {
                string tempRemuxFile = outputFilePath + ".remux.mp4";
                bool remuxSuccess = await RemuxWithFFmpegAsync(rawConcatFile, tempRemuxFile, isTsFormat, cancellationToken);
                if (remuxSuccess && File.Exists(tempRemuxFile) && new FileInfo(tempRemuxFile).Length > 1024)
                {
                    if (File.Exists(outputFilePath)) { try { File.Delete(outputFilePath); } catch { } }
                    File.Move(tempRemuxFile, outputFilePath, true);
                    try { if (File.Exists(rawConcatFile)) File.Delete(rawConcatFile); } catch { }
                    return true;
                }
                else
                {
                    try { if (File.Exists(tempRemuxFile)) File.Delete(tempRemuxFile); } catch { }
                }
            }

            // Never promote raw MPEG-TS as MP4 if remux failed
            if (isTsFormat && (targetExt == ".mp4" || targetExt == ".m4v"))
            {
                Console.WriteLine("[SegmentMerger] Warning: FFmpeg remuxing failed for MPEG-TS stream targeting MP4.");
                return false;
            }

            if (File.Exists(outputFilePath)) { try { File.Delete(outputFilePath); } catch { } }
            File.Move(rawConcatFile, outputFilePath, true);

            return File.Exists(outputFilePath) && new FileInfo(outputFilePath).Length > 0;
        }
        finally
        {
            if (cleanUpTemp)
            {
                CleanUp(tempDirectory);
            }
        }
    }

    private static async Task DirectBinaryMergeAsync(List<SegmentItem> segments, string outputFilePath, CancellationToken cancellationToken)
    {
        var orderedSegments = segments.OrderBy(s => s.Index).ToList();
        long totalActualBytes = orderedSegments.Sum(s => File.Exists(s.LocalTempPath) ? new FileInfo(s.LocalTempPath).Length : 0L);
        string tempOutputFile = outputFilePath + ".tmp_" + Guid.NewGuid().ToString("N");

        await using (var outputStream = new FileStream(tempOutputFile, FileMode.Create, FileAccess.Write, FileShare.None, 1048576, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (totalActualBytes > 0)
            {
                outputStream.SetLength(totalActualBytes);
            }

            const int mergeBufferSize = 524288;
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(mergeBufferSize);
            try
            {
                foreach (var seg in orderedSegments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(seg.LocalTempPath))
                    {
                        var fileInfo = new FileInfo(seg.LocalTempPath);
                        if (fileInfo.Length == 0) continue;

                        await using var inputStream = new FileStream(seg.LocalTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        int bytesRead;
                        while ((bytesRead = await inputStream.ReadAsync(buffer.AsMemory(0, mergeBufferSize), cancellationToken)) > 0)
                        {
                            await outputStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                        }
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            await outputStream.FlushAsync(cancellationToken);
        }

        if (File.Exists(outputFilePath))
        {
            try { File.Delete(outputFilePath); } catch { }
        }

        try
        {
            File.Move(tempOutputFile, outputFilePath, true);
        }
        catch
        {
            File.Copy(tempOutputFile, outputFilePath, true);
            try { File.Delete(tempOutputFile); } catch { }
        }
    }

    private static async Task<bool> RemuxWithFFmpegAsync(string inputFile, string outputFile, bool isTsFormat, CancellationToken cancellationToken)
    {
        string ffmpegPath = SaveZonix.Core.MediaHelper.GetFfmpegPath();

        List<string[]> argumentCandidates = isTsFormat
            ? new List<string[]>
            {
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-map", "0:v:0?", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "copy", "-bsf:a", "aac_adtstoasc", "-movflags", "+faststart", outputFile },
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-map", "0:v:0?", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputFile },
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-c", "copy", "-movflags", "+faststart", outputFile },
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-map", "0:v:0?", "-map", "0:a:0?", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "22", "-c:a", "aac", "-movflags", "+faststart", outputFile }
            }
            : new List<string[]>
            {
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy", "-movflags", "+faststart", outputFile },
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-c", "copy", "-movflags", "+faststart", outputFile },
                new[] { "-nostdin", "-y", "-fflags", "+genpts", "-i", inputFile, "-map", "0:v:0?", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputFile }
            };

        foreach (var args in argumentCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (success, exitCode, _, stderr, timedOut) = await SaveZonix.Core.MediaHelper.RunProcessAsync(
                ffmpegPath, args, TimeSpan.FromSeconds(180), cancellationToken);

            if (timedOut)
            {
                Console.WriteLine("[SegmentMerger] FFmpeg remux timed out and was stopped.");
                try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }
                return false;
            }

            if (success && File.Exists(outputFile) && new FileInfo(outputFile).Length > 1024)
            {
                return true;
            }

            string firstErr = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "Unknown error";
            Console.WriteLine($"[SegmentMerger] Remux candidate exited {exitCode}: {firstErr}");
            try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }
        }

        return false;
    }

    internal static bool IsFFmpegAvailable()
    {
        try
        {
            string ffmpegPath = SaveZonix.Core.MediaHelper.GetFfmpegPath();
            if (Path.IsPathRooted(ffmpegPath) && File.Exists(ffmpegPath)) return true;

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process == null) return false;
            if (!process.WaitForExit(2000))
            {
                SaveZonix.Core.MediaHelper.SafeKillProcessTree(process);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CleanUp(string tempDirectory)
    {
        try
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, true);
            }
        }
        catch { }
    }
}
