using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>当前认证连接的展示信息。屏幕状态缺失或无法识别时为 null。</summary>
public sealed record DeviceStatus(string? DeviceType, string? Model, bool? IsScreenOn,
    string ConnectionMethod, string LanAddress);

public interface IDeviceStatusTransport
{
    /// <summary>只观察已有连接。先投递当前快照，失去连接时投递 null，释放订阅时停止投递。</summary>
    IDisposable SubscribeDeviceStatus(TransferDevice device, ChannelWriter<DeviceStatus?> updates);
}
