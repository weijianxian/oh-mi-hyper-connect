using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public sealed record RecentPhoneApp(string PackageName, string Name)
{
    public const int MaxIconBytes = 256 * 1024;
    public const int MaxTotalIconBytes = 1024 * 1024;

    /// <summary>仅供本次选择器在内存中解码，缺失或无法配对时为空。</summary>
    public ReadOnlyMemory<byte> IconPng { get; init; }

    public static bool IsSupportedIconSize(uint width, uint height) =>
        width is > 0 and <= 1024 && height is > 0 and <= 1024 && (ulong)width * height <= 512 * 512;
}

/// <summary>按需读取当前已认证设备的最近应用，仅供用户选择。</summary>
public interface IRecentAppsTransport
{
    Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(TransferDevice device, CancellationToken cancellationToken);
}
