using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SaveZonix.Core;
using StreamHelper.Services;
using Zonix.Core;

namespace SaveZonix.Endpoints;

public static class ExtensionEndpoints
{
    private const int MaxProxyImageBytes = 10 * 1024 * 1024; // 10 MB

    private static readonly HashSet<string> AllowedImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/png",
        "image/webp",
        "image/gif",
        "image/avif",
        "image/bmp"
    };

    public static WebApplication MapExtensionEndpoints(this WebApplication app)
    {
        // Image Stealth Proxy: Strict SSRF guard + safe raster MIME allowlist + bounded size + no XSS/open-redirect
        app.MapGet("/api/proxy-image", async (HttpContext ctx, string url, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(url) ||
                !StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false) ||
                !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            {
                return Results.BadRequest(new { success = false, message = "Invalid or blocked image URL." });
            }

            try
            {
                using var client = StreamSecurityHelper.CreatePublicHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
                using var resp = await StreamSecurityHelper.SendPublicWithSafeRedirectsAsync(
                    client,
                    u => new HttpRequestMessage(HttpMethod.Get, u),
                    uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct);

                if (!resp.IsSuccessStatusCode)
                    return Results.NotFound();

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (!AllowedImageMimeTypes.Contains(mediaType))
                {
                    if (mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(mediaType))
                        mediaType = "image/jpeg";
                    else
                        return Results.BadRequest(new { success = false, message = "Target URL did not return a permitted raster image." });
                }

                if (resp.Content.Headers.ContentLength is > MaxProxyImageBytes)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                byte[] buf = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
                {
                    if (ms.Length + read > MaxProxyImageBytes)
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    ms.Write(buf, 0, read);
                }

                ctx.Response.Headers.XContentTypeOptions = "nosniff";
                ctx.Response.Headers.CacheControl = "public, max-age=86400";
                return Results.Bytes(ms.ToArray(), mediaType);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Proxy Image Notice] {ex.Message}");
                return Results.NotFound();
            }
        });

        app.MapGet("/api/proxy/thumbnail", (string url) =>
        {
            if (string.IsNullOrWhiteSpace(url) || !StreamSecurityHelper.IsSafePublicDownloadUrl(url, out _, allowBareYouTubeId: false))
                return Results.BadRequest();

            return Results.Redirect($"/api/proxy-image?url={Uri.EscapeDataString(url)}");
        });

        // Extension Recent Downloads Sync API (User-scoped when authenticated; guest-scoped otherwise)
        app.MapGet("/api/extension/recent-downloads", async (HttpContext ctx, IDownloadHistoryService historyService) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            string? callerId = ctx.User.Identity?.IsAuthenticated == true
                ? ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                : null;

            var (items, _) = !string.IsNullOrWhiteSpace(callerId)
                ? await historyService.GetUserDownloadsAsync(callerId, 1, 30, null, "Completed", null)
                : await historyService.GetGuestDownloadsAsync(1, 30, null, "Completed", null);

            var list = items.Select(i =>
            {
                var cleanTitle = (string.IsNullOrWhiteSpace(i.Title) || i.Title.Equals("Video.mp4", StringComparison.OrdinalIgnoreCase) || i.Title.Equals("Video", StringComparison.OrdinalIgnoreCase))
                    ? (!string.IsNullOrWhiteSpace(i.FileName) && !i.FileName.Equals("video.mp4", StringComparison.OrdinalIgnoreCase) ? i.FileName : "Media Item")
                    : i.Title;

                var cleanFileName = !string.IsNullOrWhiteSpace(i.FileName) && !i.FileName.Equals("video.mp4", StringComparison.OrdinalIgnoreCase)
                    ? i.FileName
                    : (cleanTitle.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? cleanTitle : $"{cleanTitle}.mp4");

                return new
                {
                    id = i.Id,
                    title = cleanTitle,
                    filename = cleanFileName,
                    quality = string.IsNullOrWhiteSpace(i.Quality) ? "1080p Full HD" : i.Quality,
                    size = string.IsNullOrWhiteSpace(i.FormattedFileSize) ? "Completed" : i.FormattedFileSize,
                    site = string.IsNullOrWhiteSpace(i.Platform) ? "Web Stream" : i.Platform,
                    thumbnail = !string.IsNullOrWhiteSpace(i.ThumbnailUrl) ? i.ThumbnailUrl : "",
                    downloadId = (int?)null,
                    timestamp = i.CreatedAt.ToString("o")
                };
            }).Where(i => !i.title.Equals("video.mp4", StringComparison.OrdinalIgnoreCase));

            return Results.Ok(new { success = true, items = list });
        });

        app.MapPost("/api/extension/clear-history", async (HttpContext ctx, IDownloadHistoryService historyService) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();

            string? callerId = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(callerId)) return Results.Unauthorized();

            var success = await historyService.ClearAllDownloadsAsync(callerId);
            return Results.Ok(new { success });
        });

        app.MapDelete("/api/extension/history/{id}", async (HttpContext ctx, string id, IDownloadHistoryService historyService) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            var decodedId = Uri.UnescapeDataString(id);
            var existing = await historyService.GetDownloadByIdAsync(decodedId);
            if (existing == null) return Results.NotFound(new { success = false });

            string? callerId = ctx.User.Identity?.IsAuthenticated == true
                ? ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)
                : null;

            if (!string.IsNullOrWhiteSpace(existing.UserId) &&
                !string.Equals(existing.UserId, callerId, StringComparison.Ordinal) &&
                !ctx.User.IsInRole("Admin"))
            {
                return Results.Forbid();
            }

            var deleted = await historyService.DeleteDownloadAsync(decodedId, callerId);
            return Results.Ok(new { success = deleted });
        });

        app.MapPost("/api/extension/install-browser", (HttpContext ctx) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            try
            {
                string? extensionPath = MediaHelper.GetExtensionDirectory();
                if (string.IsNullOrEmpty(extensionPath) || !Directory.Exists(extensionPath))
                {
                    return Results.NotFound(new { success = false, message = "SaveZonix Extension folder could not be located." });
                }

                string[] browserCandidates =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BraveSoftware", "Brave-Browser", "Application", "brave.exe")
                };

                string browserExe = browserCandidates.FirstOrDefault(File.Exists) ?? "chrome.exe";

                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
                        psi.ArgumentList.Add(extensionPath);
                        Process.Start(psi)?.Dispose();
                    }
                }
                catch { }

                return Results.Ok(new
                {
                    success = true,
                    message = "Extension folder opened! Enable Developer mode and load unpacked folder into chrome://extensions",
                    browser = Path.GetFileNameWithoutExtension(browserExe),
                    extensionFolder = extensionPath
                });
            }
            catch (Exception ex)
            {
                return Results.Problem(detail: ex.Message, title: "Failed to locate extension");
            }
        });

        app.MapPost("/api/extension/open-folder", (HttpContext ctx) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            try
            {
                string? extensionPath = MediaHelper.GetExtensionDirectory();
                if (!string.IsNullOrEmpty(extensionPath) && Directory.Exists(extensionPath))
                {
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            var psi = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
                            psi.ArgumentList.Add(extensionPath);
                            Process.Start(psi)?.Dispose();
                        }
                    }
                    catch { }

                    return Results.Ok(new { success = true, path = extensionPath });
                }
                return Results.NotFound(new { success = false, message = "Extension folder not found." });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { success = false, message = ex.Message });
            }
        });

        app.MapGet("/api/extension/download-zip", () =>
        {
            try
            {
                string? zipFile = MediaHelper.EnsureExtensionZipExists();
                if (!string.IsNullOrEmpty(zipFile) && File.Exists(zipFile))
                {
                    return Results.File(zipFile, "application/zip", "SaveZonix-Extension.zip");
                }
                return Results.NotFound(new { success = false, message = "Extension archive could not be generated." });
            }
            catch (Exception ex)
            {
                return Results.Problem(detail: ex.Message, title: "Failed to download extension archive");
            }
        });

        app.MapGet("/api/extension/info", () =>
        {
            string defaultInstallDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "SaveZonix", "Extension");
            string? extensionPath = MediaHelper.GetExtensionDirectory();
            bool exists = !string.IsNullOrEmpty(extensionPath) && Directory.Exists(extensionPath);
            string extVersion = AppConstants.AppVersion;

            if (exists)
            {
                try
                {
                    string manifestJsonPath = Path.Combine(extensionPath!, "manifest.json");
                    if (File.Exists(manifestJsonPath))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifestJsonPath));
                        if (doc.RootElement.TryGetProperty("version", out var vEl) && !string.IsNullOrWhiteSpace(vEl.GetString()))
                        {
                            extVersion = vEl.GetString()!;
                        }
                    }
                }
                catch { }
            }

            string? hostExe = FindSaveZonixHostExecutable();
            var (hostConfigured, originCount) = ReadNativeHostStatus();
            string fingerprint = ComputeExtensionFingerprint(extensionPath);

            return Results.Ok(new
            {
                success = true,
                version = extVersion,
                fingerprint,
                extensionPath = extensionPath ?? defaultInstallDir,
                exists,
                defaultInstalledPath = defaultInstallDir,
                nativeHostAvailable = !string.IsNullOrEmpty(hostExe),
                nativeHostConfigured = hostConfigured,
                registeredOrigins = originCount
            });
        });

        app.MapGet("/api/extension/version", () =>
        {
            string? extensionPath = MediaHelper.GetExtensionDirectory();
            string extVersion = AppConstants.AppVersion;
            if (!string.IsNullOrEmpty(extensionPath) && Directory.Exists(extensionPath))
            {
                try
                {
                    string manifestJsonPath = Path.Combine(extensionPath, "manifest.json");
                    if (File.Exists(manifestJsonPath))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifestJsonPath));
                        if (doc.RootElement.TryGetProperty("version", out var vEl) && !string.IsNullOrWhiteSpace(vEl.GetString()))
                            extVersion = vEl.GetString()!;
                    }
                }
                catch { }
            }
            return Results.Ok(new
            {
                success = true,
                version = extVersion,
                fingerprint = ComputeExtensionFingerprint(extensionPath)
            });
        });

        app.MapPost("/api/extension/register-host", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!StreamSecurityHelper.IsTrustedLocalOrigin(ctx.Request.Headers.Origin, ctx.Request.Host.Value))
                return Results.Forbid();

            if (!OperatingSystem.IsWindows())
            {
                return Results.BadRequest(new { success = false, message = "Windows native host registration is only available on Windows." });
            }

            string? hostExe = FindSaveZonixHostExecutable();
            if (string.IsNullOrEmpty(hostExe) || !File.Exists(hostExe))
            {
                return Results.NotFound(new
                {
                    success = false,
                    message = "SaveZonixHost.exe not found yet. Run the Windows installer or publish SaveZonixHost to register the browser bridge."
                });
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = hostExe,
                    Arguments = "--register",
                    WorkingDirectory = Path.GetDirectoryName(hostExe) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return Results.Problem(title: "Host Registration Failed", detail: "Could not start SaveZonixHost.exe");
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

                Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> stdErrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);

                string stdOut = await stdOutTask;
                string stdErr = await stdErrTask;
                var (hostConfigured, originCount) = ReadNativeHostStatus();

                return Results.Ok(new
                {
                    success = proc.ExitCode == 0,
                    message = proc.ExitCode == 0
                        ? $"Browser bridge synced! Registered {originCount} SaveZonix extension ID(s) for Chrome & Edge."
                        : "Native host registration returned a non-zero exit code.",
                    nativeHostConfigured = hostConfigured,
                    registeredOrigins = originCount,
                    details = string.IsNullOrWhiteSpace(stdOut) ? stdErr.Trim() : stdOut.Trim()
                });
            }
            catch (Exception ex)
            {
                return Results.Problem(detail: ex.Message, title: "Failed to sync browser bridge");
            }
        });

        return app;
    }

    private static string ComputeExtensionFingerprint(string? extensionPath)
    {
        if (string.IsNullOrEmpty(extensionPath) || !Directory.Exists(extensionPath))
            return string.Empty;
        try
        {
            int count = 0;
            long maxTicks = 0;
            foreach (var file in Directory.EnumerateFiles(extensionPath, "*", SearchOption.AllDirectories))
            {
                count++;
                long ticks = File.GetLastWriteTimeUtc(file).Ticks;
                if (ticks > maxTicks) maxTicks = ticks;
            }
            return $"{count}:{maxTicks}";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? FindSaveZonixHostExecutable()
    {
        string[] directCandidates =
        {
            Path.Combine(AppContext.BaseDirectory, "SaveZonixHost.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SaveZonix", "SaveZonixHost.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "SaveZonix-App", "bin", "Release", "net10.0", "win-x64", "publish", "SaveZonixHost.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "SaveZonixHost", "bin", "Release", "net10.0-windows", "win-x64", "SaveZonixHost.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "SaveZonixHost", "bin", "Debug", "net10.0-windows", "win-x64", "SaveZonixHost.exe"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SaveZonixHost", "bin", "Release", "net10.0-windows", "win-x64", "SaveZonixHost.exe"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SaveZonixHost", "bin", "Debug", "net10.0-windows", "win-x64", "SaveZonixHost.exe")
        };

        foreach (var raw in directCandidates)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string full = Path.GetFullPath(raw);
                if (File.Exists(full)) return full;
            }
            catch { }
        }

        return null;
    }

    private static (bool Configured, int OriginCount) ReadNativeHostStatus()
    {
        try
        {
            string manifestFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SaveZonix", "com.savezonix.launcher.json");
            if (!File.Exists(manifestFile)) return (false, 0);

            using var doc = JsonDocument.Parse(File.ReadAllText(manifestFile));
            if (doc.RootElement.TryGetProperty("allowed_origins", out var origins) && origins.ValueKind == JsonValueKind.Array)
            {
                return (true, origins.GetArrayLength());
            }
            return (true, 0);
        }
        catch
        {
            return (false, 0);
        }
    }
}
