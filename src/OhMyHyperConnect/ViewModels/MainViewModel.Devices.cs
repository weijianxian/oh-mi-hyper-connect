using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    private const string PreferenceSaveError = "设备设置保存失败，重启后可能恢复之前的设置。请刷新设备重试。";
    private sealed record PendingDeviceSave(DeviceCacheSnapshot Snapshot, bool PreferencesChanged);

    private DeviceCatalog _catalog = new();
    private Task<PendingDeviceSave?> _cacheWrite = Task.FromResult<PendingDeviceSave?>(null);
    private bool _devicesPageActive;
    private CancellationTokenSource? _powerRequest;
    private long? _powerReadAt;
    private DevicePower? _devicePower;

    internal IReadOnlyList<RememberedDevice> DeviceChoices => _catalog.Choices;
    internal RememberedDevice? OfflineDevice => IsDeviceOffline ? _catalog.Selected : null;
    internal string? CurrentDeviceId => _catalog.Selected?.StableId;
    internal DeviceViewModel? CurrentDevice { get; private set; }
    internal DevicePower? CurrentDevicePower
    {
        get => _devicePower;
        private set => SetProperty(ref _devicePower, value);
    }
    internal IReadOnlyList<TransferItemViewModel> DeviceTransfers => Transfers
        .Where(item => item.DeviceId == CurrentDeviceId)
        .Where((item, index) => index < 2 || item.IsActive)
        .ToArray();

    public string DeviceTitle => _catalog.Selected?.Name ?? "我的设备";
    public bool HasDeviceTitle => _catalog.Selected != null;
    public bool HasNoDeviceTitle => !HasDeviceTitle;
    public bool RememberedClipboardEnabled => _catalog.Selected?.ClipboardEnabled == true;
    public bool RememberedNotificationsEnabled => _catalog.Selected?.NotificationsEnabled == true;
    public bool RememberedLocalRingEnabled => _catalog.Selected?.LocalRingEnabled == true;
    public bool IsDeviceConnected => CurrentDevice is not null;
    public bool ShowCachedDevice => HasDeviceTitle && !IsDeviceConnected;
    public bool IsDeviceConnecting => ShowCachedDevice && IsDiscovering;
    public bool IsDeviceOffline => ShowCachedDevice && !IsDiscovering;

    public string DeviceConnectionStatus
    {
        get
        {
            if (LanStatus is { } status) return status;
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
        DiagnosticLog.Info("Device", "切换当前设备。");
        UpdateDeviceSelection(stableId);
    }

    internal void ForgetOfflineDevice(RememberedDevice device)
    {
        // 同一稳定标识也可能已重新上线或属于另一次登录。确认时只接受打开弹层的那份缓存。
        if (IsChangingAccount || !IsSignedIn || _session == null || !ReferenceEquals(OfflineDevice, device) ||
            _session.Devices.Any(item => item.StableId == device.StableId) ||
            !_catalog.ForgetOffline(device.StableId)) return;

        UpdateDeviceSelection();
        _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
    }

    internal bool IsPreferredRecipient(string stableId) =>
        DeviceChoices.Any(device => device.StableId == stableId && device.PreferredRecipient);

    internal void SetPreferredRecipient(DeviceViewModel device, string stableId, bool enabled)
    {
        if (_session == null || !device.IsCurrentDevice(this) || device.Device.StableId != stableId ||
            CurrentDeviceId != stableId || !DeviceCards.Contains(device)) return;
        var previous = _catalog.Snapshot;
        _catalog.SetPreferredRecipient(stableId, enabled);
        if (previous != _catalog.Snapshot)
            _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
    }

    internal Action<string, ScreenWindowPlacement> CreateScreenPlacementWriter(DeviceViewModel model)
    {
        var session = _session;
        return (id, placement) =>
        {
            if (session == null || _session != session || !IsSignedIn || IsChangingAccount ||
                !DeviceCards.Contains(model) || model.Device.StableId != id) return;
            var previous = _catalog.Snapshot;
            _catalog.SetScreenPlacement(id, placement);
            if (previous != _catalog.Snapshot)
                _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
        };
    }

    internal void SetDevicesPageActive(bool active)
    {
        if (_devicesPageActive == active) return;
        _devicesPageActive = active;
        if (active) _ = RefreshPowerAsync();
        else DismissDeviceQueries();
    }

    private void DismissDeviceQueries()
    {
        CurrentDevice?.DismissRelay();
        CurrentDevice?.DismissDeviceStatus();
        CancelPowerQuery();
    }

    private void CancelPowerQuery()
    {
        var request = _powerRequest;
        _powerRequest = null;
        request?.Cancel();
    }

    private async Task RefreshPowerAsync(bool force = false)
    {
        if (!_devicesPageActive || CurrentDevice is not { } card || _powerRequest != null) return;
        // 只在进入页面、设备变化或手动刷新时读取，避免为了电量反复建立 PC 主连接。
        if (!force && _powerReadAt is { } at && Environment.TickCount64 - at < 60_000) return;
        using var request = new CancellationTokenSource();
        _powerRequest = request;
        DevicePower? power = null;
        try
        {
            power = await card.GetDevicePowerAsync(request.Token);
            DiagnosticLog.Info("Power", power is { Percentage: <= 100 }
                ? "已读取设备电量。" : "设备未返回有效电量。");
        }
        catch (Exception) when (request.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Power", "读取电量失败", error);
        }
        if (_powerRequest != request || CurrentDevice != card) return;
        _powerRequest = null;
        _powerReadAt = Environment.TickCount64;
        CurrentDevicePower = power is { Percentage: <= 100 } ? power : null;
    }

    private void RememberClipboard(string stableId, bool enabled)
    {
        var previous = _catalog.Snapshot;
        _catalog.SetClipboardEnabled(stableId, enabled);
        if (previous == _catalog.Snapshot) return;
        OnPropertyChanged(nameof(RememberedClipboardEnabled));
        _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
    }

    private void RememberClipboardFormats(string stableId, ClipboardOptions formats)
    {
        var previous = _catalog.Snapshot;
        _catalog.SetClipboardFormats(stableId, formats);
        if (previous != _catalog.Snapshot)
            _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
    }

    internal void DisableCachedLocalRing(string stableId)
    {
        if (IsSignedIn && ShowCachedDevice && CurrentDeviceId == stableId && RememberedLocalRingEnabled)
            RememberLocalRing(stableId, false);
    }

    private void RememberLocalRing(string stableId, bool enabled)
    {
        var previous = _catalog.Snapshot;
        _catalog.SetLocalRingEnabled(stableId, enabled);
        if (previous == _catalog.Snapshot) return;
        OnPropertyChanged(nameof(RememberedLocalRingEnabled));
        _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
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
        _ = QueueDeviceSaveAsync(_catalog.Snapshot, preferencesChanged: true);
    }

    private void UpdateDeviceSelection(string? selectedId = null)
    {
        var previous = _catalog.Snapshot;
        _catalog.Update(Devices, selectedId);
        _session?.UpdateReconnectDevices(_catalog.Snapshot);
        var selected = DeviceCards.FirstOrDefault(card => card.Device.StableId == CurrentDeviceId);
        if (CurrentDevice != selected)
        {
            DismissDeviceQueries();
            CurrentDevice = selected;
            CurrentDevicePower = null;
            _powerReadAt = null;
            _ = RefreshPowerAsync();
        }
        OnPropertyChanged(nameof(DeviceTitle));
        OnPropertyChanged(nameof(HasDeviceTitle));
        OnPropertyChanged(nameof(HasNoDeviceTitle));
        OnPropertyChanged(nameof(RememberedLocalRingEnabled));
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

    private async Task QueueDeviceSaveAsync(DeviceCacheSnapshot? next = null, bool preferencesChanged = false)
    {
        var write = SaveDevicesAsync(_cacheWrite, next, preferencesChanged);
        _cacheWrite = write;
        var pending = await write;
        // 只让当前会话队尾的结果更新提示，避免较早的失败覆盖后续保存结果。
        if (_session is null || _cacheWrite != write) return;
        if (pending?.PreferencesChanged == true) Error = PreferenceSaveError;
        else if (Error == PreferenceSaveError) Error = null;
    }

    private async Task<PendingDeviceSave?> SaveDevicesAsync(
        Task<PendingDeviceSave?> previous, DeviceCacheSnapshot? next = null, bool preferencesChanged = false)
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
            // 后续整份快照也包含尚未写入的同步偏好，任一次保存成功即可清除标记。
            return new PendingDeviceSave(snapshot, preferencesChanged || failed?.PreferencesChanged == true);
        }
    }
}
