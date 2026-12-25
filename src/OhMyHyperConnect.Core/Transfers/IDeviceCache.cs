namespace OhMyHyperConnect.Core.Transfers;

public sealed record RememberedDevice(string StableId, string Name, bool ClipboardEnabled = false);
public sealed record DeviceCacheSnapshot(IReadOnlyList<RememberedDevice> Devices, string? SelectedId)
{
    public const int MaxDevices = 20;
}

/// <summary>按当前账号保存宿主已合并、排好序的设备快照。</summary>
public interface IDeviceCache
{
    /// <summary>未登录、缓存不可用或读取时登录会话已变更时返回 null。</summary>
    Task<DeviceCacheSnapshot?> LoadDevicesAsync(CancellationToken cancellationToken);

    /// <summary>整份替换当前账号的快照。未登录或保存期间切换会话时跳过写入。</summary>
    Task SaveDevicesAsync(DeviceCacheSnapshot snapshot, CancellationToken cancellationToken);
}
