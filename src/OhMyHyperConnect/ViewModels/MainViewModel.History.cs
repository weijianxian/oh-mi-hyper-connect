namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    internal bool IsCurrentTransfer(TransferItemViewModel item) =>
        _session != null && IsSignedIn && !IsChangingAccount &&
        _transfersById.TryGetValue(item.Id, out var current) && ReferenceEquals(current, item);

    internal int RemoveFinishedTransfers(IReadOnlyList<TransferItemViewModel> targets)
    {
        if (_session is not { } session || !IsSignedIn || IsChangingAccount) return 0;
        var removed = session.RemoveFinishedTransfers(targets
            .Where(item => !item.IsActive && IsCurrentTransfer(item)).Select(item => item.Id));
        if (removed.Count == 0 || _session != session) return 0;

        // 先让旧记录的复制、重发和通知回调失效，再发布集合变化。
        var ids = removed.Select(item => item.Id).ToHashSet();
        foreach (var id in ids) _transfersById.Remove(id);
        foreach (var sender in _senders.Values) sender.UpdateQueuedRetry(ids);
        SendHistory.Remove(removed);
        if (ids.Count == Transfers.Count) Transfers.Clear();
        else
        {
            for (int index = Transfers.Count - 1; index >= 0; index--)
                if (ids.Contains(Transfers[index].Id)) Transfers.RemoveAt(index);
        }
        UpdateTransferSummaries();
        return removed.Count;
    }

    private void UpdateTransferSummaries()
    {
        OnPropertyChanged(nameof(DeviceTransfers));
        var recent = Transfers.Where((item, index) => index < 2 || item.IsActive).ToArray();
        if (!RecentTransfers.SequenceEqual(recent)) RecentTransfers = recent;
    }
}
