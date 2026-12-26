using System.Runtime.CompilerServices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class FileSendViewModel
{
    private Guid? _queuedBatchTask;

    internal FileSendHistory? History { get; init; }
    internal FileSendHistory.Batch? QueuedRetry => _queuedBatchTask is { } id ? History?.PendingBatch(id) : null;

    internal void UpdateQueuedRetry(IReadOnlySet<Guid> removed)
    {
        if (_queuedBatchTask is { } id && removed.Contains(id))
            _queuedBatchTask = History?.RemainingBatchTask(id, removed);
    }

    private static string DescribeIncompleteBatch(TransferSnapshot?[] results, int completed, bool canRetry)
    {
        var failed = results.Count(result => result?.Progress.Phase == TransferPhase.Failed);
        var declined = results.Count(result => result?.Progress.Phase == TransferPhase.Declined);
        var cancelled = results.Count(result => result?.Progress.Phase == TransferPhase.Cancelled);
        var message = $"已送达 {completed}/{results.Length} 台设备。";
        if (failed > 0) message += $"{failed} 台失败。";
        if (declined > 0) message += $"{declined} 台已拒绝。";
        if (cancelled > 0) message += $"{cancelled} 台已取消。";
        var unsubmitted = results.Count(result => result == null);
        if (unsubmitted > 0) message += $"{unsubmitted} 台未能提交发送。";
        return message + (canRetry && (failed > 0 || unsubmitted > 0)
            ? "可在传输记录中仅重试失败设备。" : "请查看传输记录。");
    }
}

/// <summary>同一登录会话的发送源索引。只在 UI 线程按任务 ID 访问，不保留设备连接或待发列表的命令。</summary>
internal sealed class FileSendHistory
{
    private const int MaxTasks = 128;
    private const int MaxFiles = 4096;
    private const int MaxPathChars = 2 * 1024 * 1024;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly List<Guid> _order = [];
    private readonly ConditionalWeakTable<TransferSnapshot, object> _removedResults = new();
    private int _files;
    private int _pathChars;

    internal int Generation { get; private set; }
    internal event Action? Changed;

    private sealed record Entry(Batch Batch, string DeviceId, TransferPhase Phase);

    internal sealed class Batch(IReadOnlyList<FileItem> files, bool multiple)
    {
        internal IReadOnlyList<FileItem> Files { get; } = files;
        internal int PathChars { get; } = files.Sum(file => file.Path.Length);
        internal bool Multiple { get; } = multiple;
        internal int References { get; set; }
        internal Dictionary<string, Guid> Failures { get; } = new(StringComparer.Ordinal);

        internal bool CanRetry(TransferItemViewModel item) =>
            item.Phase == TransferPhase.Failed && Failures.TryGetValue(item.DeviceId, out var id) && id == item.Id;
    }

    internal Batch? Find(TransferItemViewModel item) =>
        item.Direction == TransferDirection.Send && _entries.TryGetValue(item.Id, out var entry) &&
        entry.DeviceId == item.DeviceId && entry.Phase == item.Phase ? entry.Batch : null;

    internal Batch? PendingBatch(Guid id) =>
        _entries.TryGetValue(id, out var entry) && entry.Batch.Failures.Count > 0 ? entry.Batch : null;

    internal Guid? RemainingBatchTask(Guid id, IReadOnlySet<Guid> removed)
    {
        if (!_entries.TryGetValue(id, out var entry)) return null;
        foreach (var remaining in entry.Batch.Failures.Values)
            if (!removed.Contains(remaining)) return remaining;

        // 领取重试后 Failures 可能暂时为空。用同批仍在的失败记录定位批次，菜单仍只展示可重试的映射。
        foreach (var (otherId, other) in _entries)
            if (other.Batch == entry.Batch && other.Phase == TransferPhase.Failed && !removed.Contains(otherId))
                return otherId;
        return null;
    }

    private bool HasFailure(Batch batch, string deviceId, Guid id) =>
        _entries.TryGetValue(id, out var entry) && entry.Batch == batch && entry.DeviceId == deviceId &&
        entry.Phase == TransferPhase.Failed;

    // 先核对整批，再领取选中的失败任务。其他设备仍可独立重试。
    internal RetryClaim? BeginRetry(Batch batch, IReadOnlyList<FileItem> files, IEnumerable<TransferDevice> targets)
    {
        if (!ReferenceEquals(batch.Files, files)) return null;
        var pending = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            var deviceId = target.StableId;
            if (!batch.Failures.TryGetValue(deviceId, out var id) || !HasFailure(batch, deviceId, id) ||
                !pending.TryAdd(deviceId, id)) return null;
        }
        if (pending.Count == 0) return null;

        var claim = new RetryClaim(this, Generation, batch, pending);
        foreach (var deviceId in pending.Keys) batch.Failures.Remove(deviceId);
        try
        {
            Changed?.Invoke();
            return claim;
        }
        catch
        {
            claim.Dispose();
            throw;
        }
    }

    internal sealed class RetryClaim(FileSendHistory history, int generation, Batch batch,
        Dictionary<string, Guid> pending) : IDisposable
    {
        // 领取会同步通知界面，提交前再核对原记录和当前会话。
        internal bool CanSubmit(string deviceId) =>
            history.Generation == generation && pending.TryGetValue(deviceId, out var id) &&
            history.HasFailure(batch, deviceId, id) && !batch.Failures.ContainsKey(deviceId);

        internal void Submitted(string deviceId) => pending.Remove(deviceId);

        public void Dispose()
        {
            if (pending.Count == 0 || history.Generation != generation) return;
            history.RestoreUnsubmitted(batch, pending);
        }
    }

    private void RestoreUnsubmitted(Batch batch, Dictionary<string, Guid> pending)
    {
        // 等待其他设备期间，原记录可能已被移除或淘汰。只补回仍在索引中的旧失败，保留新映射。
        var restored = false;
        foreach (var (deviceId, id) in pending)
            if (HasFailure(batch, deviceId, id) && batch.Failures.TryAdd(deviceId, id)) restored = true;
        pending.Clear();
        if (restored) Changed?.Invoke();
    }

    internal Guid? Remember(int generation, IReadOnlyList<FileItem> files, TransferSnapshot?[] results, Batch? retry)
    {
        if (Generation != generation) return null;
        if (files.Any(file => file.Source is not { Index: not 0 } stamp || stamp.Length != file.Size) ||
            files.Sum(file => (long)file.Path.Length) > MaxPathChars) return null;

        // 每批只保存一份原始清单，重试沿用这份清单，避免重新展开目录或保留移除按钮的闭包。
        var batch = retry ?? new Batch(files.Select(file => new FileItem(new TransferFile(file.FileName, file.Size),
            file.Path) { Source = file.Source, FromFolder = file.FromFolder }).ToArray(), results.Length > 1);
        foreach (var result in results)
        {
            if (result is not { Direction: TransferDirection.Send, IsFinished: true } ||
                _removedResults.TryGetValue(result, out _)) continue;
            var deviceId = result.Device.StableId;
            var entry = new Entry(batch, deviceId, result.Progress.Phase);
            if (!_entries.TryAdd(result.Id, entry)) continue;
            _order.Add(result.Id);
            if (batch.References++ == 0)
            {
                _files += batch.Files.Count;
                _pathChars += batch.PathChars;
            }
            if (entry.Phase == TransferPhase.Failed) batch.Failures[deviceId] = result.Id;
        }

        while (_order.Count > MaxTasks || _files > MaxFiles || _pathChars > MaxPathChars)
        {
            Release(_order[0]);
            _order.RemoveAt(0);
        }
        Changed?.Invoke();
        return batch.Failures.Count == 0 ? null : batch.Failures.Values.First();
    }

    internal void Remove(IReadOnlyList<TransferSnapshot> removed)
    {
        foreach (var result in removed)
        {
            if (result.Direction != TransferDirection.Send) continue;
            // 多设备发送等整批结束才登记。弱键只拦截尚在等待其他设备的原始结果。
            if (!Release(result.Id)) _removedResults.GetOrCreateValue(result);
        }
        _order.RemoveAll(id => !_entries.ContainsKey(id));
        Changed?.Invoke();
    }

    private bool Release(Guid id)
    {
        if (!_entries.Remove(id, out var entry)) return false;
        var batch = entry.Batch;
        if (batch.Failures.GetValueOrDefault(entry.DeviceId) == id) batch.Failures.Remove(entry.DeviceId);
        if (--batch.References == 0)
        {
            _files -= batch.Files.Count;
            _pathChars -= batch.PathChars;
        }
        return true;
    }

    internal void Clear()
    {
        Generation++;
        _entries.Clear();
        _order.Clear();
        _removedResults.Clear();
        _files = _pathChars = 0;
        Changed?.Invoke();
    }
}
