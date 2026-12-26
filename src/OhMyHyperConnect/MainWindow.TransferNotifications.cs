using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Storage;
using Launcher = Windows.System.Launcher;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private readonly HashSet<TransferItemViewModel> _observedTransfers = [];
    private readonly Dictionary<Guid, WindowsPhoneNotifications.TransferReceipt> _transferReceipts = [];
    private WindowsPhoneNotifications? _transferNotifications;
    private TransferNotificationSetting? _transferNotificationSetting;
    private CancellationTokenSource? _transferNotificationSession;
    private Task _transferSubmission = Task.CompletedTask;
    private Task _transferActivation = Task.CompletedTask;
    private (TransferHistory.Record Record, CancellationTokenSource Request)? _submittingTransfer;
    private (TransferHistory.Record Record, CancellationTokenSource Request)? _activatingTransfer;
    private bool _mainWindowActive;
    private readonly Action<TransferItemViewModel, CancellationToken> _revealTransfer;

    internal async Task InitializeTransferNotificationsAsync(WindowsPhoneNotifications notifications)
    {
        if (_closing || _transferNotificationSetting != null) return;
        _transferNotifications = notifications;
        _transferNotificationSetting = new TransferNotificationSetting(notifications, UpdateTransferNotifications);
        _settings.SystemSettings.Children.Insert(1, _transferNotificationSetting.View);
        Activated += TrackWindowActivation;
        await _transferNotificationSetting.PendingSave;
        if (_closing) return;
        ViewModel.PropertyChanged += TransferAccountChanged;
        UpdateTransferNotifications();
    }

    private void TrackWindowActivation(object sender, WindowActivatedEventArgs args) =>
        _mainWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;

    private bool MainWindowInFront => _mainWindowActive && AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void TransferAccountChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.IsSignedIn) or nameof(ViewModel.IsChangingAccount))
            UpdateTransferNotifications();
    }

    private void UpdateTransferNotifications()
    {
        if (_closing || !ViewModel.IsSignedIn || ViewModel.IsChangingAccount || _transferNotificationSetting?.Enabled != true)
        {
            StopTransferNotifications();
            return;
        }
        if (_transferNotificationSession != null) return;
        _transferNotificationSession = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        ViewModel.Transfers.CollectionChanged += TransferRecordsChanged;
        // 用户中途开启时，只接续仍在传输的任务。
        foreach (var item in ViewModel.Transfers.Where(item => item.IsActive)) ObserveTransfer(item);
    }

    private void TransferRecordsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset)
        {
            if (_submittingTransfer is { } sending && !sending.Record.IsCurrent) sending.Request.Cancel();
            if (_activatingTransfer is { } opening && !opening.Record.IsCurrent) opening.Request.Cancel();
            // 仅终态记录可移除。最后一条移除后撤下旧通知组，继续监听尚在传输的任务。
            if (args.Action == NotifyCollectionChangedAction.Reset || ViewModel.Transfers.Count == _observedTransfers.Count)
            {
                StopTransferNotifications();
                UpdateTransferNotifications();
            }
            else if (args.OldItems != null && _transferNotificationSession is { } session)
            {
                foreach (TransferItemViewModel item in args.OldItems)
                    if (_transferReceipts.Remove(item.Id, out var receipt))
                        _transferSubmission = WithdrawTransferAsync(_transferSubmission, receipt, session.Token);
            }
            return;
        }
        if (args.Action != NotifyCollectionChangedAction.Add || args.NewItems == null) return;
        // 快速完成的任务可能在第一次合并快照时已经结束。
        foreach (TransferItemViewModel item in args.NewItems) ObserveTransfer(item);
    }

    private async Task WithdrawTransferAsync(Task previous, WindowsPhoneNotifications.TransferReceipt receipt,
        CancellationToken session)
    {
        await previous;
        if (!session.IsCancellationRequested)
            await _transferNotifications!.RemoveTransferNotificationAsync(receipt, session);
    }

    private void ObserveTransfer(TransferItemViewModel item)
    {
        if (!item.IsActive) NotifyTransferResult(item);
        else if (_observedTransfers.Add(item)) item.PropertyChanged += TransferProgressChanged;
    }

    private void TransferProgressChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not TransferItemViewModel { IsActive: false } item || !_observedTransfers.Remove(item)) return;
        item.PropertyChanged -= TransferProgressChanged;
        NotifyTransferResult(item);
    }

    private void UnobserveTransfers()
    {
        foreach (var item in _observedTransfers) item.PropertyChanged -= TransferProgressChanged;
        _observedTransfers.Clear();
    }

    private void NotifyTransferResult(TransferItemViewModel item)
    {
        if (_closing || _transferNotificationSession == null || MainWindowInFront ||
            item.Phase is not (TransferPhase.Completed or TransferPhase.Failed)) return;
        var record = new TransferHistory.Record(ViewModel, item);
        _transferSubmission = SubmitTransferAsync(_transferSubmission, record, _transferNotificationSession.Token);
    }

    private async Task SubmitTransferAsync(Task previous, TransferHistory.Record record, CancellationToken token)
    {
        await previous;
        if (token.IsCancellationRequested || _closing || MainWindowInFront || record.CurrentItem is not { } item ||
            _transferReceipts.ContainsKey(item.Id) || _transferNotifications is not { } notifications ||
            _transferNotificationSetting is not { Enabled: true } setting) return;
        var id = item.Id;
        var dispatcher = DispatcherQueue;
        var direction = item.Direction == TransferDirection.Send ? "发送" : "接收";
        var title = item.Failed ? $"文件{direction}失败" : $"文件{direction}完成";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        _submittingTransfer = (record, request);
        try
        {
            var receipt = await notifications.ShowTransferAsync(title, $"{item.Title} · {item.Files.Count} 个文件",
                record.CanOpenFolder,
                expires => QueueActivation(expires, null),
                record.CanCopyAll ? expires => QueueActivation(expires, TransferHistory.GetClipboardSequenceNumber()) : null,
                request.Token);
            if (token.IsCancellationRequested || _transferNotificationSession?.Token != token) return;
            // 记录可能在系统接收通知后、UI 收到回执前被移除。此时使用仍有效的会话撤回。
            if (request.IsCancellationRequested || !record.IsCurrent)
            {
                await notifications.RemoveTransferNotificationAsync(receipt, token);
                return;
            }
            _transferReceipts.Add(id, receipt);
            setting.ReportSubmission(null);
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested || !record.IsCurrent) return;
            setting.ReportSubmission(error is NotificationUnavailableException
                ? "无法使用 Windows 通知，请检查系统通知权限并以普通用户身份运行应用。"
                : "未能提交互传通知，请在传输记录中查看结果。");
        }
        finally { _submittingTransfer = null; }

        // 通知回调在线程池上执行。复制时先记下点击时的剪贴板序号，再等待 UI 调度和前一次操作。
        void QueueActivation(DateTimeOffset expires, uint? copySequence)
        {
            dispatcher.TryEnqueue(() =>
            {
                if (!IsCurrent()) return;
                _transferActivation = ActivateTransferAsync(_transferActivation, record, copySequence, IsCurrent, token);
            });

            bool IsCurrent() => !token.IsCancellationRequested && !_closing && setting.Enabled &&
                _transferNotificationSession?.Token == token && expires > DateTimeOffset.UtcNow && record.IsCurrent;
        }
    }

    private async Task ActivateTransferAsync(Task previous, TransferHistory.Record record, uint? copySequence,
        Func<bool> isCurrent, CancellationToken session)
    {
        await previous;
        if (!isCurrent() || record.CurrentItem is not { } item) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(session);
        var token = request.Token;
        _activatingTransfer = (record, request);
        try
        {
            if (copySequence is { } sequence)
            {
                if (record.CanCopyAll) await CopyTransferFilesAsync(record, sequence, isCurrent, token);
                return;
            }

            // 目录只来自本次会话已完成的接收记录。目录被移动时回到记录，不重新创建。
            var openFolder = record.CanOpenFolder;
            if (openFolder)
            {
                try
                {
                    var folder = await StorageFolder.GetFolderFromPathAsync(item.Destination!).AsTask(token);
                    if (!isCurrent()) return;
                    if (await Launcher.LaunchFolderAsync(folder).AsTask(token)) return;
                }
                catch (Exception) when (!token.IsCancellationRequested) { }
            }
            if (!isCurrent()) return;
            BringToFront();
            await _dialogGate.WaitAsync(token);
            try
            {
                if (!isCurrent()) return;
                _navigation.SelectedItem = _transferItem;
                ShowPage(_transferItem, showHistory: true);
                _revealTransfer(item, session);
                if (openFolder) ViewModel.Error = "无法打开本次接收文件夹，请检查文件夹位置和访问权限。";
            }
            finally { _dialogGate.Release(); }
        }
        catch (Exception)
        {
            if (isCurrent()) ViewModel.Error = copySequence.HasValue
                ? "复制文件失败，请在传输记录中重试。"
                : "请在文件互传中查看本次传输记录。";
        }
        finally { _activatingTransfer = null; }
    }

    private async Task CopyTransferFilesAsync(TransferHistory.Record record, uint sequence, Func<bool> isCurrent,
        CancellationToken token)
    {
        var error = await record.CopyAllAsync(sequence, isCurrent, FocusForRetry, token);
        if (!isCurrent()) return;
        if (!MainWindowInFront)
        {
            try
            {
                await _transferNotifications!.ShowTransferCopyResultAsync(error, token);
                return;
            }
            catch (Exception)
            {
                // 系统通知被禁用时，在主窗口提示复制失败，不展开含文件名的详情。
                if (!isCurrent()) return;
            }
        }
        if (error == null) return;
        ViewModel.Error = error;
        if (!MainWindowInFront) BringToFront();

        bool FocusForRetry()
        {
            if (!isCurrent() || MainWindowInFront || sequence != TransferHistory.GetClipboardSequenceNumber()) return false;
            BringToFront();
            return true;
        }
    }

    private void StopTransferNotifications()
    {
        if (_transferNotificationSession is not { } session) return;
        _transferNotificationSession = null;
        ViewModel.Transfers.CollectionChanged -= TransferRecordsChanged;
        UnobserveTransfers();
        _transferReceipts.Clear();
        // 立即撤销已排队的点击，后续登录的首条投递须等待旧通知组清理完毕。
        _transferSubmission = ClearAsync(_transferSubmission, _transferActivation);

        async Task ClearAsync(Task submission, Task activation)
        {
            using (session)
            {
                try { await Task.WhenAll(session.CancelAsync(), submission, activation); }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.TraceWarning($"结束互传通知失败（0x{error.HResult:X8}）。");
                }
                await _transferNotifications!.ClearTransferNotificationsAsync();
            }
        }
    }

    private Task CloseTransferNotificationsAsync()
    {
        Activated -= TrackWindowActivation;
        ViewModel.PropertyChanged -= TransferAccountChanged;
        StopTransferNotifications();
        return Task.WhenAll(_transferSubmission, _transferNotificationSetting?.PendingSave ?? Task.CompletedTask);
    }
}
