using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// 线格式依据 xiaomi-interconnect da220f1 的 ringfind/packet.rs 和 runtime/sync/ringfind.rs。
// shared_channel 的 caller 在业务帧内，外层信封和加密由媒体通道处理。
internal static class XiaomiRingProtocol
{
    private const byte Start = 1;
    private const byte Stop = 2;
    private const byte Notification = 4;

    internal static byte[] Request(bool start, string uid, string deviceName, long unixMilliseconds)
    {
        if (start && (string.IsNullOrWhiteSpace(uid) || uid.Contains('/') ||
                      string.IsNullOrWhiteSpace(deviceName) || deviceName.Contains('/')))
            throw new InvalidDataException("响铃请求缺少有效的账号或本机名称。");

        // StopRing 的两个占位字段是固定字面值，时间戳取本次下发的 Unix 毫秒数。
        var timestamp = unixMilliseconds.ToString(CultureInfo.InvariantCulture);
        var text = start ? $"{uid}/{deviceName}/{timestamp}" : $"userName/deviceName/{timestamp}";
        return [3, 0, start ? Start : Stop, .. Encoding.UTF8.GetBytes(text)];
    }

    internal static int? ReadResponse(ReadOnlySpan<byte> frame, bool start)
    {
        // 响铃回执只有一至两字节的最短大端状态码。排除其他 caller、请求和旧操作的回执。
        if (frame.Length is not (4 or 5) || frame[0] != 6 || frame[1] != 1 ||
            (frame.Length == 5 && frame[3] == 0)) return null;
        var status = frame.Length == 4 ? frame[3] : BinaryPrimitives.ReadUInt16BigEndian(frame[3..]);
        if (frame[2] == (start ? Start : Stop)) return status;

        // 方法 4 还会异步通知中断、失去音频焦点、超时、手动停止和服务关闭。
        return frame[2] == Notification && status is 100 or 101 or >= 300 and <= 304 ? status : null;
    }

    internal static async Task<DeviceRingResult> ExchangeAsync(IXiaomiMediaChannel channel, bool start,
        string uid, string deviceName, DeviceRingCommand command, CancellationToken cancellationToken)
    {
        using var response = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
            start ? command.StopRequested : CancellationToken.None);
        response.CancelAfter(TimeSpan.FromSeconds(6));
        var accepted = false;
        var ringing = false;
        try
        {
            response.Token.ThrowIfCancellationRequested();
            var request = Request(start, uid, deviceName, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await channel.SendAsync(request, response.Token);
            MediaTrace.Log.Packet($"Ring -> method={request[2]}");
            if (start) command.Progress.Report(DeviceRingProgress.WaitingForPhone);
            while (true)
            {
                var frame = await channel.ReceiveAsync(response.Token);
                response.Token.ThrowIfCancellationRequested();
                var status = ReadResponse(frame, start);
                MediaTrace.Log.Packet($"Ring <- bytes={frame.Length} status={status}");
                switch (status)
                {
                    case 0 when !accepted && !ringing:
                        accepted = true;
                        if (start) command.Progress.Report(DeviceRingProgress.Accepted);
                        break;
                    case 100 when start && !ringing:
                        // 首次确认后继续接收手机自行停止的通知，重复回执不能延长观察期限。
                        ringing = true;
                        response.CancelAfter(TimeSpan.FromSeconds(31));
                        command.Progress.Report(DeviceRingProgress.Ringing);
                        break;
                    case 101: return DeviceRingResult.Stopped;
                    case 200: return DeviceRingResult.Failed;
                    case 201: return DeviceRingResult.Unsupported;
                    case 300: return DeviceRingResult.Interrupted;
                    case 301: return DeviceRingResult.AudioFocusLost;
                    case 302: return DeviceRingResult.Expired;
                    case 303: return DeviceRingResult.StoppedOnPhone;
                    case 304: return DeviceRingResult.ServiceClosed;
                }
            }
        }
        catch (OperationCanceledException) when (response.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !(start && command.StopRequested.IsCancellationRequested))
        {
            return !start && accepted ? DeviceRingResult.StopAccepted : DeviceRingResult.Unconfirmed;
        }
    }
}
