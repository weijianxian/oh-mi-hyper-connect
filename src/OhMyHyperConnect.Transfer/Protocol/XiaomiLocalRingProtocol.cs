using System.Globalization;
using System.Text;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// 线格式参照 xiaomi-interconnect 的 ringfind/packet、shared_channel/router 和线路记录。
// 通道只处理 caller 3 的请求。caller 6 是查找手机的回执，不能控制电脑的声音。
internal sealed class XiaomiLocalRingProtocol(IXiaomiMediaChannel media, string uid, Action validate)
    : ILocalRingChannel
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaxFrameLength = 128 * 1024;

    public async Task<LocalRingRequest> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = await media.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            validate();
            if (Decode(frame, uid) is { } request) return request;
        }
    }

    internal static LocalRingRequest? Decode(ReadOnlySpan<byte> frame, string uid)
    {
        if (frame is [3, 0, 2]) return new(LocalRingCommand.Stop);
        if (frame is [3, 0, 3]) return new(LocalRingCommand.GetStatus);
        if (frame is [3, 0, 4]) return new(LocalRingCommand.StopService);
        if (frame.Length > MaxFrameLength || frame is not [3, 0, 1 or 2, ..]) return null;

        var start = frame[2] == 1;
        string body;
        try { body = StrictUtf8.GetString(frame[3..]); }
        catch (DecoderFallbackException) { return null; }

        if (!start && body.Any(char.IsControl)) return null;

        // 停止命令既有只带时间戳的格式，也有使用固定占位字段或追加字段的格式。
        var fields = body.Split('/');
        if (!start)
        {
            if (fields.Length >= 2)
            {
                var placeholder = fields[0] == "userName" && fields[1] == "deviceName";
                if (!placeholder && (string.IsNullOrWhiteSpace(uid) || fields[0] != uid)) return null;
            }
            return new(LocalRingCommand.Stop, Timestamp(fields.Length >= 3 ? fields[2] :
                fields.Length == 1 ? fields[0] : "") ?? 0);
        }

        if (fields is not [var user, var name, var time])
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(uid) || user != uid ||
            string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return null;

        return Timestamp(time) is { } timestamp ? new(LocalRingCommand.Start, timestamp) : null;
    }

    private static long? Timestamp(string time)
    {
        if (time.Length is 0 or > 15 || !time.All(char.IsAsciiDigit) ||
            !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp) ||
            timestamp <= 0 || timestamp > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
        return timestamp;
    }

    public async Task ReplyAsync(LocalRingCommand? command, LocalRingState state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        validate();
        using var send = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        send.CancelAfter(TimeSpan.FromSeconds(3));
        // 交给原通道的可靠队列后继续读取，以便及时处理手机的停止请求。
        await media.SendAsync(Encode(command, state), send.Token, waitForAck: false).ConfigureAwait(false);
    }

    internal static byte[] Encode(LocalRingCommand? command, LocalRingState state)
    {
        byte method = command switch
        {
            LocalRingCommand.Start => 1,
            LocalRingCommand.Stop => 2,
            LocalRingCommand.GetStatus => 3,
            null => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        var status = state switch
        {
            LocalRingState.Ringing => 100,
            LocalRingState.AudioFailed => 200,
            LocalRingState.StoppedByUser when command == null => 303,
            LocalRingState.TimedOut when command == null => 302,
            LocalRingState.Interrupted when command == null => 300,
            _ => 101
        };
        return status <= byte.MaxValue
            ? [6, 1, method, (byte)status]
            : [6, 1, method, (byte)(status >> 8), (byte)status];
    }
}
