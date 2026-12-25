using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    private DeviceCatalog _catalog = new();
    private Task<DeviceCacheSnapshot?> _cacheWrite = Task.FromResult<DeviceCacheSnapshot?>(null);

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
        _cacheWrite = SaveDevicesAsync(_cacheWrite, _catalog.Snapshot);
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
        OnPropertyChanged(nameof(CurrentDevice));
        OnPropertyChanged(nameof(DeviceTransfers));
        OnPropertyChanged(nameof(ShowCachedDevice));
        OnPropertyChanged(nameof(IsDeviceConnected));
        OnPropertyChanged(nameof(IsDeviceConnecting));
        OnPropertyChanged(nameof(IsDeviceOffline));
        OnPropertyChanged(nameof(DeviceConnectionStatus));
        if (previous != _catalog.Snapshot)
            _cacheWrite = SaveDevicesAsync(_cacheWrite, _catalog.Snapshot);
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

    private async Task<DeviceCacheSnapshot?> SaveDevicesAsync(
        Task<DeviceCacheSnapshot?> previous, DeviceCacheSnapshot? next = null)
    {
        // 按选择顺序写入。文件暂时被占用时只保留最新快照，刷新或关闭时补写。
        var failed = await previous.ConfigureAwait(false);
        var snapshot = next ?? failed;
        if (snapshot is null) return null;
        try
        {
            await Task.Run(() => deviceCache.SaveDevicesAsync(snapshot, CancellationToken.None)).ConfigureAwait(false);
            return null;
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("未能保存本机设备缓存。");
            return snapshot;
        }
    }
}
