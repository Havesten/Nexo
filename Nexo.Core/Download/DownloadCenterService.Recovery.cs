using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Storage;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private sealed record Recovery(DownloadRequest Request, string? Shared, string? OriginalShared, string? Failure);
    private static readonly JsonSerializerOptions RecoveryJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        IgnoreReadOnlyProperties = true,
        IncludeFields = true
    };
    private static string JournalPath(Guid id) => Path.Combine(NexoPaths.DataRoot, "downloads", id.ToString("N"));
    private int _recovering;
    private readonly object _journalGate = new();
    private volatile bool _exiting;
    internal bool HasTransfers => !_activeDownloads.IsEmpty;

    private static string SerializePending(DownloadRequest request, string? failure = null)
    {
        var saved = new Recovery(request with { Preview = null }, request.Target?.SharedDirectory,
            request.Modification?.Original.SharedDirectory, failure);
        return JsonSerializer.Serialize(saved, RecoveryJson);
    }
    private static void Forget(Guid id) => LauncherStore.Delete(JournalPath(id));

    // Publish a batch only after all of its retry information is durable. Never
    // hold the database lock while registering cancellation or starting workers.
    private Task<System.Collections.Immutable.ImmutableArray<Guid>> ScheduleAsync(
        IReadOnlyList<(DownloadRequest Request, Minecraft.GameInstallWorkspace.PathLease? Lease)> entries, CancellationToken ct, Guid? replaces = null)
        => Task.Run(() =>
        {
            var records = entries.Select(pair => (Id: Guid.NewGuid(), Json: SerializePending(pair.Request))).ToArray();
            lock (_journalGate)
            {
                if (_exiting) throw new InvalidOperationException("正在退出。");
                LauncherStore.Transaction(db =>
                {
                    if (replaces is { } old)
                    {
                        if (!_requests.ContainsKey(old) && !db.Exists(JournalPath(old)))
                            throw new InvalidOperationException("原任务已删除。");
                        db.Delete(JournalPath(old));
                    }
                    foreach (var row in records)
                    {
                        ct.ThrowIfCancellationRequested();
                        db.Write(JournalPath(row.Id), row.Json);
                    }
                    return true;
                });
                for (int i = 0; i < entries.Count; i++)
                    Schedule(records[i].Id, entries[i].Request, entries[i].Lease, ct);
            }
            return System.Collections.Immutable.ImmutableArray.CreateRange(records.Select(row => row.Id));
        }, ct);

    private void FinishJournal(Guid id, DownloadRequest request, DownloadTaskControl control, DownloadTaskProgress? result)
    {
        lock (_journalGate)
        {
            RememberFinished(id);
            if (result?.IsFailed == true && _requests.ContainsKey(id))
                LauncherStore.Write(JournalPath(id), SerializePending(request, result.ErrorMessage));
            else if (!control.PreserveForRetry || result?.IsCompleted == true)
                Forget(id);
        }
    }

    // Active tasks keep their requests. Older failures can be retried from SQLite.
    private void RememberFinished(Guid id)
    {
        _finishedRequests.Enqueue(id);
        if (_finishedRequests.Count > 512) _requests.TryRemove(_finishedRequests.Dequeue(), out _);
    }

    private static Recovery? RestoreRequest(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize<Recovery>(json, RecoveryJson) is not { Request.Item.Title: { Length: > 0 } } entry ||
                entry.Request.Modification is { Original: null } || entry.Request.MinecraftRoot == null) return null;
            var request = entry.Request;
            if (request.Target is { } target) request = request with { Target = target with { SharedDirectory = entry.Shared } };
            if (request.Modification is { } edit) request = request with
            {
                Modification = edit with { Original = edit.Original with { SharedDirectory = entry.OriginalShared } }
            };
            return entry with { Request = request };
        }
        catch (JsonException) { return null; } // Preserve newer journal formats.
    }

    internal int RecoverTransfers()
    {
        if (Interlocked.Exchange(ref _recovering, 1) != 0) return 0;
        try { VerifiedSegments.Trim(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var count = 0;
        lock (_journalGate)
        {
            if (_exiting) return 0;
            foreach (var (id, json) in LauncherStore.PendingDownloads())
            {
                if (_activeDownloads.ContainsKey(id) || _requests.ContainsKey(id) || RestoreRequest(json) is not { } entry) continue;
                var request = entry.Request;
                _requests[id] = request;
                RememberFinished(id);
                _queue.Writer.TryWrite(new DownloadTaskProgress(id, request.Item.Title,
                    entry.Failure == null ? "上次未完成" : "下载失败", 0, request.Item.SizeBytes, 0, false, true,
                    entry.Failure ?? "点击重试继续。", InstanceName: request.Target?.Name));
                count++;
            }
        }
        return count;
    }

    internal async Task StopForExitAsync()
    {
        DownloadTaskControl[] controls;
        lock (_journalGate)
        {
            _exiting = true;
            controls = [.. _activeDownloads.Values];
        }
        foreach (var entry in controls) entry.Cancel(_queue.Writer, forExit: true);
        try { await Task.WhenAll(controls.Select(entry => entry.Finished)).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _exiting = false;
            throw new IOException("任务仍在收尾，请稍后退出。");
        }
    }
}
