using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public sealed record DevicePower(byte Percentage, bool IsCharging);

/// <summary>按需读取已认证设备的电量。没有有效读数时返回 null，调用方取消时结束查询。</summary>
public interface IDevicePowerTransport
{
    Task<DevicePower?> GetDevicePowerAsync(TransferDevice device, CancellationToken cancellationToken);
}
