namespace OhMyHyperConnect.Core.Transfers;

public sealed partial class TransferSession
{
    /// <summary>只移除确认时指定的终态记录，返回实际移除的原始快照。</summary>
    public IReadOnlyList<TransferSnapshot> RemoveFinishedTransfers(IEnumerable<Guid> ids)
    {
        var targets = ids.ToHashSet();
        if (targets.Count == 0) return [];

        List<TransferSnapshot> removed = [];
        lock (_gate)
        {
            if (_stopping != null) return [];
            _transfers.RemoveAll(transfer =>
            {
                var snapshot = transfer.Snapshot;
                if (!snapshot.IsFinished || !targets.Contains(snapshot.Id)) return false;
                removed.Add(snapshot);
                return true;
            });
            // 已完成的发送 Task 也持有结果。仍在退出的任务由会话继续等待。
            if (removed.Count != 0) _sends.RemoveAll(task => task.IsCompleted);
        }
        if (removed.Count != 0) Changed?.Invoke();
        return removed;
    }
}
