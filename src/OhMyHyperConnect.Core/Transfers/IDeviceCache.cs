using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Core.Transfers;

public sealed record RememberedDevice(string StableId, string Name, bool ClipboardEnabled = false,
    bool NotificationsEnabled = false, IReadOnlyList<string>? NotificationPackages = null)
{
    // 旧缓存和新设备均只放行文本，图片及富文本须由用户另行选择。
    public ClipboardOptions ClipboardFormats { get; init; }
    public bool LocalRingEnabled { get; init; }
    public bool PreferredRecipient { get; init; }
    public ScreenWindowPlacement? ScreenPlacement { get; init; }
    public DeviceReconnectHint? ReconnectHint { get; init; }

    // 旧缓存没有通知字段。新快照与排队等待写盘的快照都独占应用列表。
    public IReadOnlyList<string>? NotificationPackages
    {
        get;
        init => field = CopyPackages(value);
    } = CopyPackages(NotificationPackages);

    private static IReadOnlyList<string>? CopyPackages(IReadOnlyList<string>? packages) =>
        packages is null ? null : Array.AsReadOnly(packages.ToArray());

    public bool Equals(RememberedDevice? other) =>
        other is not null && StableId == other.StableId && Name == other.Name &&
        ClipboardEnabled == other.ClipboardEnabled && ClipboardFormats == other.ClipboardFormats &&
        LocalRingEnabled == other.LocalRingEnabled &&
        PreferredRecipient == other.PreferredRecipient &&
        ScreenPlacement == other.ScreenPlacement &&
        ReconnectHint == other.ReconnectHint &&
        NotificationsEnabled == other.NotificationsEnabled &&
        (ReferenceEquals(NotificationPackages, other.NotificationPackages) ||
            NotificationPackages is not null && other.NotificationPackages is not null &&
            NotificationPackages.SequenceEqual(other.NotificationPackages, StringComparer.Ordinal));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(StableId);
        hash.Add(Name);
        hash.Add(ClipboardEnabled);
        hash.Add(ClipboardFormats);
        hash.Add(LocalRingEnabled);
        hash.Add(PreferredRecipient);
        hash.Add(ScreenPlacement);
        hash.Add(ReconnectHint);
        hash.Add(NotificationsEnabled);
        if (NotificationPackages is not null)
            foreach (var package in NotificationPackages) hash.Add(package);
        return hash.ToHashCode();
    }
}

/// <summary>普通投屏窗口及其显示器工作区的虚拟桌面像素坐标。</summary>
public readonly record struct ScreenWindowBounds(int X, int Y, int Width, int Height, int Dpi,
    int WorkX, int WorkY, int WorkWidth, int WorkHeight)
{
    public bool IsValid() =>
        Dpi is >= 96 and <= 960 && (X != -32_000 || Y != -32_000) &&
        ValidAxis(X, Width, WorkX, WorkWidth) && ValidAxis(Y, Height, WorkY, WorkHeight);

    private static bool ValidAxis(int start, int length, int origin, int available) =>
        start is >= -1_000_000 and <= 1_000_000 && origin is >= -1_000_000 and <= 1_000_000 &&
        length is > 0 and <= 65_535 && available is > 0 and <= 65_535 &&
        start < origin + available && start + length > origin;
}

public sealed record ScreenWindowPlacement
{
    public bool LockAspectRatio { get; init; }
    public bool NativeRightClick { get; init; }
    public bool LastLandscape { get; init; }

    // 分方向校验，丢弃异常位置时仍能使用另一方向和原有设备偏好。
    public ScreenWindowBounds? Portrait
    {
        get;
        init => field = value?.IsValid() == true ? value : null;
    }

    public ScreenWindowBounds? Landscape
    {
        get;
        init => field = value?.IsValid() == true ? value : null;
    }
}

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
