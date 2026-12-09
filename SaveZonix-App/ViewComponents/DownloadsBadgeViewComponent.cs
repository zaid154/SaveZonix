using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using SaveZonix.Core;
using SaveZonix.Services;
using StreamHelper.Services;

namespace SaveZonix.ViewComponents;

public class DownloadsBadgeViewComponent : ViewComponent
{
    private readonly IDownloadHistoryService _historyService;
    private readonly IPlaylistQueueManager _queueManager;

    public DownloadsBadgeViewComponent(
        IDownloadHistoryService historyService,
        IPlaylistQueueManager queueManager)
    {
        _historyService = historyService;
        _queueManager = queueManager;
    }

    public async Task<IViewComponentResult> InvokeAsync(bool isMobile = false)
    {
        int activeCount = 0;
        int savedCount = 0;

        try
        {
            var activeJobs = _queueManager.GetActiveJobs();
            activeCount = (activeJobs?.Sum(j => j.ActiveCount + j.QueuedCount) ?? 0) +
                          DownloadTaskManager.GetActiveSingleTasks().Count(t => !t.IsCompleted && !t.IsError && !t.IsPaused);
        }
        catch { }

        try
        {
            var user = HttpContext.User;
            string? userId = user?.Identity?.IsAuthenticated == true
                ? user.FindFirstValue(ClaimTypes.NameIdentifier)
                : null;

            var (_, totalRecords) = !string.IsNullOrWhiteSpace(userId)
                ? await _historyService.GetUserDownloadsAsync(userId, 1, 1, null, null, null)
                : await _historyService.GetGuestDownloadsAsync(1, 1, null, null, null);
            savedCount = Math.Max(0, totalRecords);
        }
        catch { }

        return View(new DownloadsBadgeModel
        {
            IsMobile = isMobile,
            ActiveCount = activeCount,
            SavedCount = savedCount
        });
    }
}

public class DownloadsBadgeModel
{
    public bool IsMobile { get; set; }
    public int ActiveCount { get; set; }
    public int SavedCount { get; set; }
}
