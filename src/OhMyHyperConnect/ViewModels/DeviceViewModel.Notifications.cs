using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal enum NotificationAppState { Inactive, Pending, NotInstalled, Confirmed, Received, DisplayFailed }

public sealed partial class DeviceViewModel
{
    private Task _notificationWork = Task.CompletedTask;
    private int _notificationRevision;
    private bool _notificationsEnabled;

    internal IReadOnlyList<string> NotificationPackages { get; private set; } = [];
    public bool CanToggleNotifications => !_disposed && NotificationPackages.Count > 0;

    [ObservableProperty]
    public partial string NotificationStatus { get; private set; } = "先选择要在电脑上显示通知的手机应用";

    [ObservableProperty]
    internal partial NotificationSubscription? NotificationState { get; private set; }

    internal NotificationAppState GetNotificationAppState(string package)
    {
        // 编辑器里尚未保存的勾选不代表已发起订阅，Windows 展示失败也有真实到达回执。
        if (_disposed || !NotificationsEnabled || !NotificationPackages.Contains(package) ||
            NotificationState is not { } state) return NotificationAppState.Inactive;
        if (state.NotInstalled.Contains(package)) return NotificationAppState.NotInstalled;
        if (!state.Packages.Contains(package)) return NotificationAppState.Pending;
        if (!state.Deliveries.TryGetValue(package, out var error)) return NotificationAppState.Confirmed;
        return error == null ? NotificationAppState.Received : NotificationAppState.DisplayFailed;
    }

    public bool NotificationsEnabled
    {
        get => _notificationsEnabled;
        set
        {
            if (!CanToggleNotifications || !SetProperty(ref _notificationsEnabled, value)) return;
            DiagnosticLog.Info("Notifications", value ? "用户开启通知同步。" : "用户关闭通知同步。");
            ApplyNotifications(explicitEnable: value);
        }
    }

    internal void RestoreNotifications(RememberedDevice? remembered, Task previousSession)
    {
        // 只在已认证的新卡交给视图前恢复，避免将启动状态当作一次手动选择写回。
        _notificationWork = previousSession;
        if (remembered?.NotificationPackages is not { } packages || !NotificationApps.IsValid(packages)) return;
        NotificationPackages = packages;
        _notificationsEnabled = remembered.NotificationsEnabled;
        _notificationWork = SyncNotificationsAsync(previousSession, _notificationRevision);
    }

    internal void SetNotificationPackages(IReadOnlyList<string> packages)
    {
        if (_disposed || !NotificationApps.IsValid(packages)) return;
        if (packages.Count == NotificationPackages.Count && packages.All(NotificationPackages.Contains)) return;
        NotificationPackages = packages.ToArray();
        OnPropertyChanged(nameof(CanToggleNotifications));
        ApplyNotifications();
    }

    private void ApplyNotifications(bool explicitEnable = false)
    {
        var updated = NotificationsEnabled && !explicitEnable && session.UpdateNotificationPackages(NotificationPackages);
        // 撤权后允许在原会话内调整独立转发范围。换选积压或旧任务已结束时，须等待用户重新开启。
        var revoked = !explicitEnable && session.NotificationPermissionRevoked;
        rememberNotifications(Device.StableId, NotificationsEnabled && !revoked, NotificationPackages);
        DiagnosticLog.Info("Notifications",
            $"应用通知选择：启用={NotificationsEnabled}，应用数={NotificationPackages.Count}，" +
            $"撤权={revoked}，增量更新={updated}。");
        if (updated) return;
        if (revoked) SetProperty(ref _notificationsEnabled, false, nameof(NotificationsEnabled));
        session.StopNotifications();
        _notificationWork = SyncNotificationsAsync(_notificationWork, ++_notificationRevision);
    }

    internal void RetryNotifications()
    {
        if (_disposed || !NotificationsEnabled || session.NotificationPermissionRevoked) return;
        if (!_notificationWork.IsCompleted)
        {
            // 运行中的订阅只核对手机清单，保留当前接收范围和 Windows 收件记录。
            if (NotificationState is not { CanRefresh: true }) return;
            if (!session.RefreshNotifications())
                NotificationStatus = "暂时无法核对通知订阅，请稍后刷新。";
            return;
        }
        _notificationWork = SyncNotificationsAsync(_notificationWork, ++_notificationRevision);
    }

    private async Task SyncNotificationsAsync(Task previous, int revision)
    {
        // 连续修改选择或开关时，旧回调和旧任务的完成结果都不能覆盖最新状态。
        bool IsCurrent() => !_disposed && revision == _notificationRevision;
        NotificationState = null;
        if (NotificationsEnabled) NotificationStatus = "正在连接手机通知服务…";
        else if (!previous.IsCompleted) NotificationStatus = "正在停止…";

        // 上一连接的释放异常由主窗口收尾时处理，后续操作仍可重新订阅。
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (!IsCurrent()) return;
        if (!NotificationsEnabled)
        {
            NotificationStatus = $"已选 {NotificationPackages.Count} 个应用，开启后在电脑上显示新通知";
            return;
        }

        var error = await session.StartNotificationsAsync(NotificationPackages, state =>
        {
            if (!IsCurrent()) return;
            if (state.Verification == NotificationVerification.Revoked &&
                NotificationState?.Verification != NotificationVerification.Revoked)
                rememberNotifications(Device.StableId, false, NotificationPackages);
            NotificationState = state;
            NotificationStatus = DescribeNotifications(state);
            DiagnosticLog.Info("Notifications",
                $"阶段={state.Phase}，核对={state.Verification}，" +
                $"已确认={state.Packages.Count}，未安装={state.NotInstalled.Count}，" +
                $"已收到={state.Deliveries.Count}。");
        });
        if (!IsCurrent()) return;
        DisableRevokedNotifications();
        NotificationState = null;
        NotificationStatus = error ?? "通知同步已停止，请重新开启。";
        if (error == null) DiagnosticLog.Info("Notifications", "通知同步已停止。");
        else DiagnosticLog.Warning("Notifications", "通知同步失败。");
    }

    // 退订或设备离线可能早于 UI 消费最后一个快照。释放收件器前直接读取设备撤权结果。
    internal void DisableRevokedNotifications()
    {
        if (!NotificationsEnabled || !session.NotificationPermissionRevoked) return;
        DiagnosticLog.Warning("Notifications", "手机撤销了通知权限。");
        SetProperty(ref _notificationsEnabled, false, nameof(NotificationsEnabled));
        if (NotificationState?.Verification != NotificationVerification.Revoked)
            rememberNotifications(Device.StableId, false, NotificationPackages);
    }

    private string DescribeNotifications(NotificationSubscription state)
    {
        var missing = state.NotInstalled.Count;
        if (missing == NotificationPackages.Count && state.Verification != NotificationVerification.Revoked)
            return "手机未安装所选应用，请更改选择。";

        // CAST 或小爱可独立转发。只有正文进入本机收件器后才计入已收到，显示失败也算到达。
        var received = state.Deliveries.Count;
        var waiting = state.Packages.Count - received;
        var pending = NotificationPackages.Count - state.Packages.Count - missing;
        var status = state.Phase switch
        {
            NotificationPhase.AwaitingPermission => "请在手机上允许通知同步",
            NotificationPhase.AwaitingForward => "等待手机转发",
            _ when received > 0 => $"已收到 {received} 个应用的通知",
            _ when waiting > 0 => $"手机已确认 {waiting} 个应用的订阅，等待首条通知",
            _ => "手机已取消订阅"
        };
        if (received > 0 && waiting > 0) status += $"，另有 {waiting} 个已确认，等待转发";
        if (pending > 0 && state.Phase != NotificationPhase.AwaitingPermission)
            status += state.AwaitingMiLinkPermission ? $"，{pending} 个等待手机授权" : $"，{pending} 个待确认";
        if (missing > 0) status += $"，{missing} 个未安装";
        status += state.Verification switch
        {
            _ when state.AwaitingMiLinkPermission => "",
            NotificationVerification.Checking => "。正在核对订阅…",
            NotificationVerification.Checked when pending > 0 => "。已核对手机清单，待确认的应用仍需逐项回执",
            NotificationVerification.Checked => "。已核对手机订阅清单",
            NotificationVerification.TimedOut => "。未收到有效核对结果，可刷新重试",
            NotificationVerification.Inconclusive => "。旧查询尚未返回，请重新连接手机后再核对",
            NotificationVerification.SubscriptionTimedOut => "。手机未回复新增应用的订阅请求，可能不会再次弹窗，可刷新核对",
            NotificationVerification.Revoked => "。手机已关闭通知同步或撤销授权，恢复权限后请关闭再开启同步",
            NotificationVerification.Unavailable => "。暂时无法核对订阅，请检查手机通知权限和转发规则",
            _ when pending > 0 && state.Packages.Count > 0 => "。手机授权后可能不再弹窗，可刷新核对",
            _ => ""
        };
        var failed = state.Deliveries.Values.Count(message => message != null);
        if (failed > 0) status += $"。{failed} 个显示失败。{state.Deliveries.Values.First(message => message != null)}";
        return status;
    }
}
