using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaveZonix.Core;
using SaveZonix.Models;
using SaveZonix.Services;
using SaveZonix.ViewModels;
using StreamHelper.Data;
using StreamHelper.Services;

namespace SaveZonix.Controllers;

[Authorize(Roles = "Admin")]
public class AdminController : Controller
{
    private readonly IAdminSettingsService _adminSettings;
    private readonly IDownloadAnalyticsService _analytics;
    private readonly IDownloadHistoryService _historyService;
    private readonly IPlaylistQueueManager _queueManager;

    public AdminController(
        IAdminSettingsService adminSettings,
        IDownloadAnalyticsService analytics,
        IDownloadHistoryService historyService,
        IPlaylistQueueManager queueManager)
    {
        _adminSettings = adminSettings;
        _analytics = analytics;
        _historyService = historyService;
        _queueManager = queueManager;
    }

    [HttpGet("/Admin")]
    [HttpGet("/Admin/Index")]
    public async Task<IActionResult> Index()
    {
        ViewData["Title"] = "Admin Control Center";
        ViewData["ActiveNav"] = "Admin";

        var model = new AdminDashboardViewModel
        {
            AdminEmail = User.FindFirstValue(ClaimTypes.Email) ?? "",
            AdminName = User.FindFirstValue(ClaimTypes.Name) ?? User.Identity?.Name ?? "Super Admin"
        };

        try
        {
            model.Settings = await _adminSettings.GetAllSettingsAsync();
        }
        catch { }

        try
        {
            var (allItems, totalRecords) = await _historyService.GetAllDownloadsAsync(1, 30, null, null, null, null);
            model.RecentDownloads = allItems;
            model.TotalDownloads = totalRecords;
            model.CompletedDownloads = allItems.Count(d => d.Status == DownloadStatus.Completed);
            model.TotalBytesDownloaded = allItems.Where(d => d.Status == DownloadStatus.Completed).Sum(d => Math.Max(d.FileSize, d.DownloadedBytes));
        }
        catch { }

        try
        {
            var activeJobs = _queueManager.GetActiveJobs();
            model.ActivePlaylistJobs = activeJobs?.Count ?? 0;
            model.ActiveSingleTasks = DownloadTaskManager.GetActiveSingleTasks()
                .Count(t => !t.IsCompleted && !t.IsError && !t.IsPaused);
        }
        catch { }

        try
        {
            var users = await _analytics.GetAllUsersAsync();
            model.Users = users;
            model.TotalUsers = users.Count;
        }
        catch { }

        return View(model);
    }

    [HttpPost("/Admin/Settings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSettings(
        string RegistrationEnabled,
        string EmailVerificationRequired,
        string Lock4KForVIP,
        string MaintenanceMode,
        int FreeDailyDownloadLimit,
        int MaxThreads,
        int StrictCdnMaxThreads,
        string LatestAppVersion,
        string DownloadUrl,
        string AnnouncementMessage)
    {
        try
        {
            var batch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RegistrationEnabled"] = string.Equals(RegistrationEnabled, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false",
                ["EmailVerificationRequired"] = string.Equals(EmailVerificationRequired, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false",
                ["Lock4KForVIP"] = string.Equals(Lock4KForVIP, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false",
                ["MaintenanceMode"] = string.Equals(MaintenanceMode, "true", StringComparison.OrdinalIgnoreCase) ? "true" : "false",
                ["FreeDailyDownloadLimit"] = Math.Clamp(FreeDailyDownloadLimit, 1, 1000).ToString(),
                ["MaxThreads"] = Math.Clamp(MaxThreads, 8, 256).ToString(),
                ["StrictCdnMaxThreads"] = Math.Clamp(StrictCdnMaxThreads, 4, 64).ToString(),
                ["LatestAppVersion"] = string.IsNullOrWhiteSpace(LatestAppVersion) ? AppConstants.AppVersion : LatestAppVersion.Trim(),
                ["DownloadUrl"] = string.IsNullOrWhiteSpace(DownloadUrl) ? "https://github.com/zaid154/SaveZonix/releases" : DownloadUrl.Trim(),
                ["AnnouncementMessage"] = (AnnouncementMessage ?? string.Empty).Trim()
            };

            await _adminSettings.UpdateSettingsAsync(batch);
            TempData["AdminSuccess"] = "Engine & system policies updated cleanly.";
        }
        catch (Exception ex)
        {
            TempData["AdminError"] = $"Unable to persist all settings: {ex.Message}";
        }

        return RedirectToAction(nameof(Index));
    }
}
