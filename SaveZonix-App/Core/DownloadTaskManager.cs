using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using SaveZonix.Models;

namespace SaveZonix.Core;

public static class DownloadTaskManager
{
    private static readonly ConcurrentDictionary<string, DownloadTaskState> _tasks = new();
    private static readonly TimeSpan FinishedRetention = TimeSpan.FromMinutes(30);

    public static ConcurrentDictionary<string, DownloadTaskState> Tasks => _tasks;

    public static bool IsTaskActive(string taskId) =>
        _tasks.TryGetValue(taskId, out var s) && IsStateActive(s);

    public static ISet<string> GetActiveTaskIds() =>
        _tasks.Where(kv => IsStateActive(kv.Value)).Select(kv => kv.Key).ToHashSet();

    public static List<DownloadTaskState> GetActiveSingleTasks() =>
        _tasks.Where(kv => IsStateActive(kv.Value)).Select(kv => kv.Value).ToList();

    private static bool IsStateActive(DownloadTaskState s)
    {
        lock (s)
        {
            return !s.IsCompleted && !s.IsError && !s.IsPaused && !s.IsCancelled;
        }
    }

    public static bool CancelTask(string taskId, bool markAsPaused = false)
    {
        if (!_tasks.TryGetValue(taskId, out var state)) return false;

        lock (state)
        {
            if (state.IsCompleted || state.IsError || state.IsCancelled)
                return false;

            if (markAsPaused)
            {
                state.IsPaused = true;
                state.Status = "Paused";
            }
            else
            {
                state.IsCancelled = true;
                state.IsPaused = false;
                state.Status = "Download Cancelled";
            }

            try { state.Cts?.Cancel(); } catch (ObjectDisposedException) { } catch { }
            return true;
        }
    }

    public static void CancelAllTasks()
    {
        foreach (var kvp in _tasks)
        {
            CancelTask(kvp.Key);
        }
    }

    public static void RegisterTask(string taskId, DownloadTaskState state)
    {
        PruneExpiredTasks();
        _tasks[taskId] = state;
    }

    public static DownloadTaskState? GetTask(string taskId)
    {
        _tasks.TryGetValue(taskId, out var state);
        return state;
    }

    public static void CompleteTaskCleanup(string taskId)
    {
        if (_tasks.TryGetValue(taskId, out var state))
        {
            lock (state)
            {
                state.FinishedAtUtc ??= DateTime.UtcNow;
                var cts = state.Cts;
                state.Cts = null;
                if (cts != null)
                {
                    try { cts.Dispose(); } catch { }
                }
            }
        }
        PruneExpiredTasks();
    }

    public static void NormalizeTelemetryNumbers(DownloadTaskState state)
    {
        if (double.IsNaN(state.Percentage) || double.IsInfinity(state.Percentage) || state.Percentage < 0) state.Percentage = 0;
        if (double.IsNaN(state.SpeedMBps) || double.IsInfinity(state.SpeedMBps) || state.SpeedMBps < 0) state.SpeedMBps = 0;
        if (double.IsNaN(state.PeakSpeedMBps) || double.IsInfinity(state.PeakSpeedMBps) || state.PeakSpeedMBps < 0) state.PeakSpeedMBps = 0;
        if (double.IsNaN(state.ElapsedSeconds) || double.IsInfinity(state.ElapsedSeconds) || state.ElapsedSeconds < 0) state.ElapsedSeconds = 0;
        if (double.IsNaN(state.EstimatedSecondsRemaining) || double.IsInfinity(state.EstimatedSecondsRemaining) || state.EstimatedSecondsRemaining < 0) state.EstimatedSecondsRemaining = 0;
        if (double.IsNaN(state.MergeSeconds) || double.IsInfinity(state.MergeSeconds) || state.MergeSeconds < 0) state.MergeSeconds = 0;
    }

    private static void PruneExpiredTasks()
    {
        if (_tasks.Count < 32) return;
        DateTime cutoff = DateTime.UtcNow - FinishedRetention;

        foreach (var kvp in _tasks)
        {
            var s = kvp.Value;
            if (s.FinishedAtUtc.HasValue && s.FinishedAtUtc.Value < cutoff)
            {
                _tasks.TryRemove(kvp.Key, out _);
            }
        }
    }
}
