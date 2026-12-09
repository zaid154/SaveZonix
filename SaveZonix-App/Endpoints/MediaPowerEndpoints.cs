using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SaveZonix.Core;
using SaveZonix.Models;
using StreamHelper.Services;
using Zonix.Core;
using Zonix.Core.Engines;

namespace SaveZonix.Endpoints;

public static class MediaPowerEndpoints
{
    private const int MaxBatchUrls = 50;
    private const int MaxCookiePayloadBytes = 1024 * 1024; // 1 MB

    public static WebApplication MapMediaPowerEndpoints(this WebApplication app)
    {
        app.MapGet("/api/power/sponsors", async (string videoId, PowerFeaturesEngine engine, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(videoId) || videoId.Trim().Length > 32)
                return Results.BadRequest(new { success = false, message = "Valid videoId is required." });

            var segments = await engine.GetSponsorSegmentsAsync(videoId.Trim(), ct);
            return Results.Ok(new { success = true, videoId = videoId.Trim(), count = segments.Count, segments });
        });

        app.MapGet("/api/power/subtitles", async (string videoId, PowerFeaturesEngine engine, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(videoId) || videoId.Trim().Length > 128)
                return Results.BadRequest(new { success = false, message = "Valid videoId is required." });

            var subs = await engine.GetAvailableSubtitlesAsync(videoId.Trim(), ct);
            return Results.Ok(new { success = true, videoId = videoId.Trim(), count = subs.Count, subtitles = subs });
        });

        app.MapPost("/api/power/trim", async (HttpContext ctx, PowerTrimRequest req, PowerFeaturesEngine engine, IDownloadHistoryService? historyService, CancellationToken ct) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (req == null || double.IsNaN(req.StartSeconds) || double.IsInfinity(req.StartSeconds) ||
                double.IsNaN(req.EndSeconds) || double.IsInfinity(req.EndSeconds) ||
                req.StartSeconds < 0 || req.EndSeconds <= req.StartSeconds)
            {
                return Results.BadRequest(new { success = false, message = "StartSeconds must be >= 0 and less than EndSeconds." });
            }

            string? resolvedInput = await MediaHelper.ResolveMediaFilePathAsync(req.InputPath, null, null, historyService);
            if (string.IsNullOrEmpty(resolvedInput) || !File.Exists(resolvedInput))
                return Results.BadRequest(new { success = false, message = "Input video file not found in downloads folder." });

            string downloadsRoot = MediaHelper.GetDownloadsDirectory();
            string outDir = Path.GetDirectoryName(resolvedInput) ?? downloadsRoot;
            if (!MediaHelper.IsPathInsideDirectory(outDir, downloadsRoot))
                outDir = downloadsRoot;

            string ext = Path.GetExtension(resolvedInput);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
            string outName = MediaHelper.SanitizeFileName($"{Path.GetFileNameWithoutExtension(resolvedInput)}_trimmed{ext}");
            string outPath = MediaHelper.GetAvailableUniqueFilePath(outDir, outName);

            bool ok = await engine.TrimVideoAsync(
                resolvedInput,
                outPath,
                TimeSpan.FromSeconds(req.StartSeconds),
                TimeSpan.FromSeconds(req.EndSeconds),
                ct);

            return ok
                ? Results.Ok(new
                {
                    success = true,
                    outputPath = outPath,
                    fileName = Path.GetFileName(outPath),
                    previewUrl = $"/api/stream/preview?fileName={Uri.EscapeDataString(Path.GetFileName(outPath))}"
                })
                : Results.Problem("Trim operation failed.");
        });

        app.MapPost("/api/batch/multi-url", (HttpContext ctx, BulkBatchCreateRequest req, BulkBatchEngine batchEngine) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (req?.Urls == null || req.Urls.Count == 0)
                return Results.BadRequest(new { success = false, message = "No valid URLs provided." });

            if (req.Urls.Count > MaxBatchUrls)
                return Results.BadRequest(new { success = false, message = $"Maximum {MaxBatchUrls} URLs allowed per batch." });

            var safeUrls = new List<string>();
            foreach (var raw in req.Urls)
            {
                if (StreamSecurityHelper.IsSafePublicDownloadUrl(raw, out _))
                    safeUrls.Add(raw.Trim());
            }

            if (safeUrls.Count == 0)
                return Results.BadRequest(new { success = false, message = "No safe public URLs found in request." });

            string downloadDir = MediaHelper.GetDownloadsDirectory();
            string batchId = batchEngine.CreateBatch(safeUrls);
            batchEngine.StartBatchBackground(batchId, downloadDir, maxConcurrency: 4);

            return Results.Ok(new { success = true, batchId, acceptedCount = safeUrls.Count });
        });

        app.MapGet("/api/batch/multi-url/{batchId}", (string batchId, BulkBatchEngine batchEngine) =>
        {
            var status = batchEngine.GetBatchStatus(batchId);
            if (status == null) return Results.NotFound(new { success = false, message = "Batch not found." });
            return Results.Ok(new { success = true, status });
        });

        // File Reveal: Opens File Explorer or Finder strictly for confined downloads
        app.MapGet("/api/file/reveal", async (HttpContext ctx, string? path, string? id, string? fileName, IDownloadHistoryService? historyService) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            string? targetPath = await MediaHelper.ResolveMediaFilePathAsync(path, id, fileName, historyService);
            string downloadsRoot = MediaHelper.GetDownloadsDirectory();
            if (!string.IsNullOrWhiteSpace(path) &&
                (string.IsNullOrWhiteSpace(targetPath) || !MediaHelper.IsPathInsideDirectory(targetPath, downloadsRoot)))
            {
                return Results.BadRequest(new { success = false, message = "Path must resolve inside downloads directory." });
            }

            if (string.IsNullOrWhiteSpace(targetPath) ||
                !MediaHelper.IsPathInsideDirectory(targetPath, downloadsRoot) ||
                !File.Exists(targetPath))
            {
                targetPath = downloadsRoot;
            }

            if (string.Equals(Environment.GetEnvironmentVariable("SAVEZONIX_TESTING"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Ok(new { success = true, resolvedPath = targetPath });
            }

            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
                    if (File.Exists(targetPath))
                        psi.ArgumentList.Add($"/select,{targetPath}");
                    else
                        psi.ArgumentList.Add(targetPath);
                    Process.Start(psi)?.Dispose();
                }
                else if (OperatingSystem.IsMacOS())
                {
                    var psi = new ProcessStartInfo { FileName = "open", UseShellExecute = false };
                    if (File.Exists(targetPath))
                    {
                        psi.ArgumentList.Add("-R");
                        psi.ArgumentList.Add(targetPath);
                    }
                    else
                    {
                        psi.ArgumentList.Add(targetPath);
                    }
                    Process.Start(psi)?.Dispose();
                }
                else
                {
                    string dir = File.Exists(targetPath) ? (Path.GetDirectoryName(targetPath) ?? downloadsRoot) : targetPath;
                    var psi = new ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false };
                    psi.ArgumentList.Add(dir);
                    Process.Start(psi)?.Dispose();
                }

                return Results.Ok(new { success = true, resolvedPath = targetPath });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.Message);
            }
        });

        // HTML5 Media Range Streaming (Confined strictly to SaveZonix Downloads directory + ownership check)
        app.MapGet("/api/stream/preview", async (HttpContext ctx, string? path, string? id, string? fileName, bool? download, IDownloadHistoryService? historyService) =>
        {
            if (!string.IsNullOrWhiteSpace(id) && historyService != null)
            {
                var record = await historyService.GetDownloadByIdAsync(id);
                if (record != null && !string.IsNullOrWhiteSpace(record.UserId))
                {
                    string? callerId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (ctx.User.Identity?.IsAuthenticated != true ||
                        (!string.Equals(callerId, record.UserId, StringComparison.Ordinal) && !ctx.User.IsInRole("Admin")))
                    {
                        return Results.Forbid();
                    }
                }
            }

            string? targetPath = await MediaHelper.ResolveMediaFilePathAsync(path, id, fileName, historyService);
            string downloadsRoot = MediaHelper.GetDownloadsDirectory();
            if (string.IsNullOrWhiteSpace(targetPath) ||
                !MediaHelper.IsPathInsideDirectory(targetPath, downloadsRoot) ||
                !File.Exists(targetPath))
            {
                return Results.NotFound(new { success = false, message = "File not found." });
            }

            string ext = Path.GetExtension(targetPath).ToLowerInvariant();
            string contentType = ext switch
            {
                ".mp4" => "video/mp4",
                ".webm" => "video/webm",
                ".mkv" => "video/x-matroska",
                ".mp3" => "audio/mpeg",
                ".m4a" => "audio/mp4",
                ".wav" => "audio/wav",
                ".flac" => "audio/flac",
                _ => "application/octet-stream"
            };

            string outName = Path.GetFileName(targetPath);
            return download == true
                ? Results.File(targetPath, contentType, fileDownloadName: outName, enableRangeProcessing: true)
                : Results.File(targetPath, contentType, enableRangeProcessing: true);
        });

        // Apple Device Optimization (Confined strictly to SaveZonix Downloads directory)
        app.MapPost("/api/media/apple-optimize", async (HttpContext ctx, AppleOptimizeRequest req, TranscoderEngine transcoder, IDownloadHistoryService? historyService, CancellationToken ct) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            string? inputPath = await MediaHelper.ResolveMediaFilePathAsync(req?.Path, req?.Id, req?.FileName, historyService);
            string downloadsRoot = MediaHelper.GetDownloadsDirectory();
            if (string.IsNullOrWhiteSpace(inputPath) ||
                !MediaHelper.IsPathInsideDirectory(inputPath, downloadsRoot) ||
                !File.Exists(inputPath))
            {
                return Results.BadRequest(new { success = false, message = "Source media file not found." });
            }

            string dir = Path.GetDirectoryName(inputPath) ?? downloadsRoot;
            if (!MediaHelper.IsPathInsideDirectory(dir, downloadsRoot))
                dir = downloadsRoot;

            string baseName = MediaHelper.SanitizeFileName(Path.GetFileNameWithoutExtension(inputPath));
            string outputPath = MediaHelper.GetAvailableUniqueFilePath(dir, $"{baseName}_Apple_Optimized.mp4");

            var result = await transcoder.OptimizeForAppleDeviceAsync(inputPath, outputPath, ct);
            if (result.Success && File.Exists(outputPath))
            {
                return Results.Ok(new
                {
                    success = true,
                    outputPath,
                    fileName = Path.GetFileName(outputPath),
                    previewUrl = $"/api/stream/preview?fileName={Uri.EscapeDataString(Path.GetFileName(outputPath))}"
                });
            }

            return Results.Problem(result.ErrorMessage);
        });

        // Browser Cookie Vault (Protected against cross-origin CSRF & oversized inputs)
        app.MapGet("/api/cookies/status", (HttpContext ctx, CookieVaultEngine vault) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            return Results.Ok(new { success = true, status = vault.GetStatus() });
        });

        app.MapPost("/api/cookies/import", (HttpContext ctx, CookieImportRequest req, CookieVaultEngine vault) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (string.IsNullOrWhiteSpace(req?.Content) || req.Content.Length > MaxCookiePayloadBytes)
                return Results.BadRequest(new { success = false, message = "Cookie content is empty or exceeds 1 MB limit." });

            bool ok = vault.ImportCookies(req.Content);
            return Results.Ok(new { success = ok, status = vault.GetStatus() });
        });

        app.MapPost("/api/cookies/clear", (HttpContext ctx, CookieVaultEngine vault) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            vault.ClearCookies();
            return Results.Ok(new { success = true, status = vault.GetStatus() });
        });

        return app;
    }
}
