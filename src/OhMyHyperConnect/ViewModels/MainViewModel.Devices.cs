using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    private const string NotificationSaveError = "通知设置保存失败，重启后可能恢复之前的设置。请刷新设备重试。";
    private sealed record PendingDeviceSave(DeviceCacheSnapshot Snapshot, bool NotificationsChanged);

    private DeviceCatalog _catalog = new();
    private Task<PendingDeviceSave?> _cacheWrite = Task.FromResult<PendingDeviceSave?>(null);

    internal IReadOnlyList<RememberedDevice> DeviceChoices => _catalog.Choices;
    internal string? CurrentDeviceId => _catalog.Selected?.StableId;
    internal DeviceViewModel? CurrentDevice { get; private set; }
    internal IReadOnlyList<TransferItemViewModel> DeviceTransfers => Transfers
        .Where(item => item.DeviceId == CurrentDeviceId)
        .Where((item, index) => index < 2 || item.IsActive)
        .ToArray();

    public string DeviceTitle => _catalog.Selected?.Name ?? "我的设备";
    public bool HasDeviceTitle => _catalog.Selected != null;
    public bool HasNoDeviceTitle => !HasDeviceTitle;
    public bool RememberedClipboardEnabled => _catalog.Selected?.ClipboardEnabled == true;
    public bool RememberedNotificationsEnabled => _catalog.Selected?.NotificationsEnabled == true;
    public bool IsDeviceConnected => CurrentDevice is not null;
    public bool ShowCachedDevice => HasDeviceTitle && !IsDeviceConnected;
    public bool IsDeviceConnecting => ShowCachedDevice && IsDiscovering;
    public bool IsDeviceOffline => ShowCachedDevice && !IsDiscovering;

    public string DeviceConnectionStatus
    {
        get
        {
            if (IsDeviceConnected) return "已连接";
            if (IsDeviceConnecting) return "正在连接";
            if (!IsDeviceOffline) return string.Empty;
            return DiscoveryError is { Length: > 0 } error ? $"设备离线。{error}" : "设备离线";
        }
    }

    internal void SelectDevice(string stableId)
    {
        if (!IsSignedIn || stableId == CurrentDeviceId || !DeviceChoices.Any(item => item.StableId == stableId))
            return;
        UpdateDeviceSelection(stableId);
    }

    private void RememberClipboard(string stableId, bool enabled)
    {
        var previous = _catalog.Snapshot;
        _catalog.SetClipboardEnabled(stableId, enabled);
        if (previous == _catalog.Snapshot) return;
        OnPropertyChanged(nameof(RememberedClipboardEnabled));
        _ = QueueDeviceSaveAsync(_catalog.Snapshot);
    }

    internal void DisableCachedNotifications(string stableId)
    {
        if (!IsSignedIn || !ShowCachedDevice || _catalog.Selected is not { NotificationsEnabled: true } selected ||
            selected.StableId != stableId) return;
        RememberNotifications(stableId, false, selected.NotificationPackages ?? []);
    }

    private void RememberNotifications(string stableId, bool enabled, IReadOnlyList<string> packages)
    {
        var previous = _catalog.Snapshot;
        _catalog.SetNotifications(stableId, enabled, packages);
        if (previous == _catalog.Snapshot) return;
        OnPropertyChanged(nameof(RememberedNotificationsEnabled));
        _ = QueueDeviceSaveAsync(_catalog.Snapshot, notificationsChanged: true);
    }

    private void UpdateDeviceSelection(string? selectedId = null)
    {
        var previous = _catalog.Snapshot;
        _catalog.Update(Devices, selectedId);
        CurrentDevice = DeviceCards.FirstOrDefault(card => card.Device.StableId == CurrentDeviceId);
        OnPropertyChanged(nameof(DeviceTitle));
        OnPropertyChanged(nameof(HasDeviceTitle));
        OnPropertyChanged(nameof(HasNoDeviceTitle));
        OnPropertyChanged(nameof(RememberedClipboardEnabled));
        OnPropertyChanged(nameof(RememberedNotificationsEnabled));
        OnPropertyChanged(nameof(CurrentDevice));
        OnPropertyChanged(nameof(DeviceTransfers));
        OnPropertyChanged(nameof(ShowCachedDevice));
        OnPropertyChanged(nameof(IsDeviceConnected));
        OnPropertyChanged(nameof(IsDeviceConnecting));
        OnPropertyChanged(nameof(IsDeviceOffline));
        OnPropertyChanged(nameof(DeviceConnectionStatus));
        if (previous != _catalog.Snapshot)
            _ = QueueDeviceSaveAsync(_catalog.Snapshot);
    }

    private async Task<DeviceCacheSnapshot?> LoadDevicesAsync(CancellationToken token)
    {
        try
        {
            return await Task.Run(() => deviceCache.LoadDevicesAsync(token), token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // 缓存独立于账号会话，读取失败时继续发现设备。
            return null;
        }
    }

    private async Task QueueDeviceSaveAsync(DeviceCacheSnapshot? next = null, bool notificationsChanged = false)
    {
        var write = SaveDevicesAsync(_cacheWrite, next, notificationsChanged);
        _cacheWrite = write;
        var pending = await write;
        // 只让当前会话队尾的结果更新提示，避免较早的失败覆盖后续保存结果。
        if (_session is null || _cacheWrite != write) return;
        if (pending?.NotificationsChanged == true) Error = NotificationSaveError;
        else if (Error == NotificationSaveError) Error = null;
    }

    private async Task<PendingDeviceSave?> SaveDevicesAsync(
        Task<PendingDeviceSave?> previous, DeviceCacheSnapshot? next = null, bool notificationsChanged = false)
    {
        // 按选择顺序写入。文件暂时被占用时只保留最新快照，刷新或关闭时补写。
        var failed = await previous.ConfigureAwait(false);
        var snapshot = next ?? failed?.Snapshot;
        if (snapshot is null) return null;
        try
        {
            await Task.Run(() => deviceCache.SaveDevicesAsync(snapshot, CancellationToken.None)).ConfigureAwait(false);
            return null;
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("未能保存本机设备缓存。");
            // 后续整份快照也包含尚未写入的通知偏好，任一次保存成功即可清除标记。
            return new PendingDeviceSave(snapshot, notificationsChanged || failed?.NotificationsChanged == true);
        }
    }
}
