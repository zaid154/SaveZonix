using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SaveZonix.Core;
using SaveZonix.Models;

namespace SaveZonix.Hubs;

[Authorize]
public class DownloadHub : Hub
{
    public async Task JoinTask(string taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId) && CanAccessTask(taskId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, $"task_{taskId}");
        }
    }

    public async Task LeaveTask(string taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"task_{taskId}");
        }
    }

    public async Task JoinQueue(string queueKey)
    {
        if (!string.IsNullOrWhiteSpace(queueKey))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, $"queue_{queueKey}");
        }
    }

    public async Task LeaveQueue(string queueKey)
    {
        if (!string.IsNullOrWhiteSpace(queueKey))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"queue_{queueKey}");
        }
    }

    public Task<DownloadTaskState?> GetTaskState(string taskId)
    {
        var task = DownloadTaskManager.GetTask(taskId);
        if (task == null || !IsAuthorizedForTask(task)) return Task.FromResult<DownloadTaskState?>(null);
        return Task.FromResult<DownloadTaskState?>(task);
    }

    public Task RequestPauseTask(string taskId)
    {
        var task = DownloadTaskManager.GetTask(taskId);
        if (task != null && IsAuthorizedForTask(task))
        {
            DownloadTaskManager.CancelTask(taskId, markAsPaused: true);
        }
        return Task.CompletedTask;
    }

    public Task RequestCancelTask(string taskId)
    {
        var task = DownloadTaskManager.GetTask(taskId);
        if (task != null && IsAuthorizedForTask(task))
        {
            DownloadTaskManager.CancelTask(taskId);
        }
        return Task.CompletedTask;
    }

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, "global_telemetry");
        await base.OnConnectedAsync();
    }

    private bool CanAccessTask(string taskId)
    {
        var task = DownloadTaskManager.GetTask(taskId);
        return task == null || IsAuthorizedForTask(task);
    }

    private bool IsAuthorizedForTask(DownloadTaskState task)
    {
        if (Context.User?.IsInRole("Admin") == true) return true;
        if (string.IsNullOrEmpty(task.UserId)) return true;
        string? callerId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrEmpty(callerId) && string.Equals(task.UserId, callerId, StringComparison.Ordinal);
    }
}
