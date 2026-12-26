using System.ComponentModel;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private readonly HashSet<TransferItemViewModel> _taskbarTransfers = [];
    private TaskbarProgress? _taskbarProgress;

    private void InitializeTaskbarProgress()
    {
        if (_closing || _taskbarProgress != null) return;
        _taskbarProgress = TaskbarProgress.Create(WinRT.Interop.WindowNative.GetWindowHandle(this),
            DispatcherQueue, ReadTaskbarProgress);
        if (_taskbarProgress == null) return;
        ViewModel.PropertyChanged += TaskbarSourceChanged;
        BindTaskbarTransfers();
    }

    private void TaskbarSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.RecentTransfers) or nameof(ViewModel.IsSignedIn)
            or nameof(ViewModel.IsChangingAccount))
            BindTaskbarTransfers();
    }

    private void BindTaskbarTransfers()
    {
        UnbindTaskbarTransfers();
        if (!_closing && ViewModel.IsSignedIn && !ViewModel.IsChangingAccount)
        {
            // RecentTransfers 始终包含全部进行中的收发任务，不受当前页面、设备和历史筛选影响。
            foreach (var item in ViewModel.RecentTransfers)
                if (item.IsActive && _taskbarTransfers.Add(item)) item.PropertyChanged += TaskbarTransferChanged;
        }
        UpdateTaskbarProgress();
    }

    private void TaskbarTransferChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not TransferItemViewModel item) return;
        // 最近两条记录进入终态时，RecentTransfers 可能仍是同一组对象。
        if (!item.IsActive)
        {
            item.PropertyChanged -= TaskbarTransferChanged;
            _taskbarTransfers.Remove(item);
        }
        else if (!string.IsNullOrEmpty(args.PropertyName) && args.PropertyName != nameof(item.Percent)) return;
        UpdateTaskbarProgress();
    }

    private void UpdateTaskbarProgress()
    {
        if (_taskbarTransfers.Count == 0) _taskbarProgress?.Clear();
        else _taskbarProgress?.RequestUpdate();
    }

    private (decimal Completed, decimal Total)? ReadTaskbarProgress()
    {
        if (_closing || !ViewModel.IsSignedIn || ViewModel.IsChangingAccount || _taskbarTransfers.Count == 0)
            return null;

        // 只按正在传输且总量已知的批次加权。并发批次相加可能超出 Int64。
        decimal completed = 0, total = 0;
        foreach (var item in _taskbarTransfers)
        {
            var progress = item.Progress;
            if (progress.Phase != TransferPhase.Transferring || progress.TotalBytes <= 0) continue;
            total += progress.TotalBytes;
            completed += Math.Clamp(progress.BytesTransferred, 0, progress.TotalBytes);
        }
        return (completed, total);
    }

    private void UnbindTaskbarTransfers()
    {
        foreach (var item in _taskbarTransfers) item.PropertyChanged -= TaskbarTransferChanged;
        _taskbarTransfers.Clear();
    }

    private void CloseTaskbarProgress()
    {
        ViewModel.PropertyChanged -= TaskbarSourceChanged;
        UnbindTaskbarTransfers();
        _taskbarProgress?.Dispose();
    }
}
