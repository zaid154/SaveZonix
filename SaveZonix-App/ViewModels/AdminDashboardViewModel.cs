using System;
using System.Collections.Generic;
using SaveZonix.Models;
using StreamHelper.Data;

namespace SaveZonix.ViewModels;

public class AdminDashboardViewModel
{
    public string AdminEmail { get; set; } = string.Empty;
    public string AdminName { get; set; } = "Administrator";
    public int TotalUsers { get; set; }
    public int TotalDownloads { get; set; }
    public int CompletedDownloads { get; set; }
    public int ActivePlaylistJobs { get; set; }
    public int ActiveSingleTasks { get; set; }
    public long TotalBytesDownloaded { get; set; }

    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SaveZonixUser> Users { get; set; } = new();
    public List<DownloadHistory> RecentDownloads { get; set; } = new();

    public string FormattedTotalBytes
    {
        get
        {
            if (TotalBytesDownloaded <= 0) return "0 MB";
            double mb = TotalBytesDownloaded / (1024.0 * 1024.0);
            return mb >= 1024 ? $"{mb / 1024.0:F2} GB" : $"{mb:F1} MB";
        }
    }
}
