using System.Text;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// 线格式依据 xiaomi-interconnect da220f1 的 shared_channel 与 deviceprofile 协议说明。
// SDK 已处理 Packet.fromBytes 信封，业务载荷依次为 caller、命令、服务类型及响应字段。
internal static class XiaomiDevicePowerProtocol
{
    private const byte RequestCaller = 2;
    private const byte ResponseCaller = 5;
    private const byte DeviceInfo = 0x80;

    internal static bool IsAdvertised(NetworkDevice device, string peerFullId)
    {
        if (device.ShortId.Length != 0 && !device.ShortId.Equals(peerFullId[..8], StringComparison.OrdinalIgnoreCase))
            return false;
        if (!device.FullId.IsEmpty && !Ascii.EqualsIgnoreCase(device.FullId.Span, peerFullId)) return false;

        var found = false;
        foreach (var service in device.Services)
        {
            if (service.App != "com.milink.service" || service.Name != "shared_channel") continue;
            if (service.HasStatus && service.Status != 1) return false;
            if (!service.Data.IsEmpty && service.Data.Span is not [1]) return false;
            found = true;
        }
        return found;
    }

    internal static byte[] Request() => [RequestCaller, 0, DeviceInfo];

    internal static DevicePower? ReadResponse(ReadOnlySpan<byte> frame)
    {
        // 手机可在电量与充电状态后附带不同长度的保留字段，只校验固定前缀和取值范围。
        if (frame.Length < 5 || frame[0] != ResponseCaller || frame[1] != 1 ||
            frame[2] != DeviceInfo || frame[3] > 100) return null;
        return new DevicePower(frame[3], frame[4] != 0);
    }
}
