namespace OhMyHyperConnect.Core.Cloud;

/// <summary>电量、充电状态和上报时间来自同一组件的同一条记录。</summary>
public sealed record CloudFindBattery(int Level, bool? Charging, DateTimeOffset? ReportedAt);

/// <summary>仅在本次授权中使用原对象查询状态。同名设备也各自独立。</summary>
public sealed class CloudFindDevice(string name, bool? online, CloudFindBattery? battery)
{
    public string Name { get; } = name;
    public bool? Online { get; } = online;
    public CloudFindBattery? Battery { get; } = battery;
}

public sealed record CloudFindDeviceList(IReadOnlyList<CloudFindDevice> Devices, int RestrictedCount, int InvalidCount);

/// <summary>由用户按次读取同账号设备的云端记录。</summary>
public interface ICloudFindDevices
{
    Task<CloudFindDeviceList> ListFindDevicesAsync(CancellationToken cancellationToken);
    Task<CloudFindDevice> GetFindDeviceStatusAsync(CloudFindDevice device, CancellationToken cancellationToken);
}
