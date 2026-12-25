namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    /// <summary>当前订阅的设备撤权结果。任务结束后仍可读取，直至用户停止或重新开启。</summary>
    public bool NotificationPermissionRevoked
    {
        get { lock (_gate) return _notificationReceiver?.PermissionRevoked == true; }
    }

    /// <summary>在当前订阅中核对手机授权，保留应用选择及本次会话的展示结果。</summary>
    public bool RefreshNotifications()
    {
        lock (_gate)
            return _shutdown == null && !_notificationTask.IsCompleted &&
                _notificationReceiver?.TryRefresh() == true;
    }
}
