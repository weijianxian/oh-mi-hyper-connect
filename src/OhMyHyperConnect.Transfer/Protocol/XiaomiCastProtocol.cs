// CAST 桌面帧参考 HyperClix 37d8b46 (MIT) hyperclix-proto/src/messages/mirror.rs。
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiCastProtocol(IXiaomiMediaChannel channel,
    Func<ChannelWriter<XiaomiNotifications.Packet>?>? notifications = null,
    Func<ProtoHandshake?>? handshakeReply = null)
{
    private const byte Mouse = 3;
    private const byte Input = 4;
    private const byte Screen = 5;
    private const byte Notification = 10;
    private const byte Command = 12;
    private const byte AudioFocus = 46;
    private const int MaxPayload = 16 * 1024 * 1024;
    private const int MaxFocusPayload = 64 * 1024;
    private static readonly MessageParser<AudioFocusMsg> FocusParser =
        AudioFocusMsg.Parser.WithDiscardUnknownFields(true);
    private ReadOnlyMemory<byte> _remaining;
    private long _packetArrived;
    private ChannelWriter<XiaomiNotifications.Packet>? _packetInbox;
    internal volatile bool Standby;

    internal static byte[] Open() => Frame(Command, new ScreenCommandMsg { Command = 4 });

    // 主桌面的 screen_id 为零。HyperOS 的 proto2 约定省略零值和按键抬起的 down。
    internal static byte[] Key(ulong sessionId, ScreenKey key, bool down)
    {
        var data = new KeyData
        {
            Code = key switch
            {
                ScreenKey.Home => 3,
                ScreenKey.Back => 4,
                ScreenKey.Up => 19,
                ScreenKey.Down => 20,
                ScreenKey.Left => 21,
                ScreenKey.Right => 22,
                ScreenKey.VolumeUp => 24,
                ScreenKey.VolumeDown => 25,
                ScreenKey.Power => 26,
                ScreenKey.Enter => 66,
                ScreenKey.Backspace => 67,
                ScreenKey.Delete => 112,
                ScreenKey.RecentApps => 187,
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            }
        };
        if (down) data.Down = true;
        var message = new InputMsg { Kind = 1, Key = data };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Input, message);
    }

    internal static byte[] Text(ulong sessionId, string text)
    {
        var message = new InputMsg { Text = text };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Input, message);
    }

    internal static byte[] Pointer(ulong sessionId, ScreenPointerAction action, ScreenPoint position)
    {
        var message = new MouseInputMsg();
        if (sessionId != 0) message.SessionId = sessionId;
        if (position.X != 0) message.X = position.X;
        if (position.Y != 0) message.Y = position.Y;
        switch (action)
        {
            case ScreenPointerAction.Press:
                message.State = 1;
                break;
            case ScreenPointerAction.Drag:
                message.Action = 5;
                message.State = 1;
                break;
            case ScreenPointerAction.Release:
                message.Action = 1;
                break;
            default:
                message.Action = action switch
                {
                    ScreenPointerAction.ScrollUp => 6,
                    ScreenPointerAction.ScrollDown => 7,
                    ScreenPointerAction.ScrollLeft => 8,
                    ScreenPointerAction.ScrollRight => 9,
                    _ => throw new ArgumentOutOfRangeException(nameof(action))
                };
                message.Scroll = 1;
                break;
        }
        return Frame(Mouse, message);
    }

    internal static byte[] Acknowledge(ulong sessionId)
    {
        var message = new ScreenAckMsg { UpdateFlag = 1 };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Screen, message);
    }

    internal static byte[] SyncAudioFocus(ulong sessionId)
    {
        // 与主屏输入一样省略零值。update_flag=1 只请求回报，静音和音量由本机处理。
        var message = new AudioFocusMsg { UpdateFlag = 1 };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(AudioFocus, message);
    }

    internal static byte[] Close(ulong sessionId)
    {
        var message = new ScreenCommandMsg();
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Command, message);
    }

    private static byte[] Frame(byte type, IMessage message)
    {
        var frame = new byte[5 + message.CalculateSize()];
        frame[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), frame.Length - 5);
        message.WriteTo(frame.AsSpan(5));
        return frame;
    }

    private static int PayloadLength(ReadOnlySpan<byte> header)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (length is < 0 or > MaxPayload)
            throw new InvalidDataException("投屏控制帧长度无效。");
        return length;
    }

    internal async Task<ScreenUpdate> ReadDesktopAsync(CancellationToken token)
    {
        while (true)
        {
            if (await ReadControlAsync(token) is ScreenUpdate update) return update;
        }
    }

    internal async Task<IMessage> ReadControlAsync(CancellationToken token)
    {
        // 一个 SDK 数据包可含多个 CAST 帧。帧头和正文均可能跨包。
        var header = new byte[5];
        while (true)
        {
            if (_remaining.IsEmpty) await FillAsync(token);
            if (_remaining.Span[0] == Handshake && handshakeReply != null)
            {
                if (await ReadHandshakeAsync(header, token))
                    await ReplyHandshakeAsync(token);
                continue;
            }
            // 按帧首字节固定收件箱。跨包期间切换应用或关闭再开启不得把旧帧交给新订阅。
            var notificationStarted = _packetArrived;
            var inbox = _remaining.Span[0] == Notification ? _packetInbox : null;
            var relay = CaptureRelay(_remaining.Span[0]);
            bool standby = Standby;
            await ReadExactlyAsync(header.Length, header, token);
            var length = PayloadLength(header);
            if (relay != null)
            {
                await ReadRelayAsync(relay, header[0], length, token);
                continue;
            }
            // 类型 46 的字段全部可选，手机可省略主桌面、媒体通道和解除静音的零值。
            if (length == 0 && header[0] != AudioFocus) continue;
            if (inbox != null && length <= XiaomiCastNotification.MaxPayload)
            {
                var data = new byte[length];
                try { await ReadExactlyAsync(length, data, token); }
                catch
                {
                    CryptographicOperations.ZeroMemory(data);
                    throw;
                }
                new XiaomiNotifications.Packet(data, IsCast: true) { Arrived = notificationStarted }.WriteTo(inbox);
                continue;
            }
            if (!standby && header[0] == AudioFocus && length <= MaxFocusPayload)
            {
                var data = new byte[length];
                try
                {
                    await ReadExactlyAsync(length, data, token);
                    if (ReadMediaFocus(data) is { } focus) return focus;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(data);
                }
                continue;
            }
            if (header[0] != Screen || standby)
            {
                await ReadExactlyAsync(length, null, token);
                continue;
            }

            var payload = new byte[length];
            await ReadExactlyAsync(length, payload, token);
            var update = ScreenUpdate.Parser.ParseFrom(payload);
            if (update.ScreenId == 0 && update.UpdateFlag == 0) return update;
        }
    }

    private static AudioFocusMsg? ReadMediaFocus(byte[] data)
    {
        try
        {
            var focus = FocusParser.ParseFrom(data);
            // 每台设备只开主桌面，只处理媒体通道的状态回报。
            return focus.ScreenId == 0 && focus.ChannelType == 0 && focus.UpdateFlag == 0 ? focus : null;
        }
        catch (InvalidProtocolBufferException)
        {
            // 焦点帧损坏不影响同一通道上的桌面更新和通知。
            return null;
        }
    }

    private async Task FillAsync(CancellationToken token)
    {
        _remaining = await channel.ReceiveAsync(token);
        if (_remaining.IsEmpty) throw new EndOfStreamException("投屏控制通道已关闭。");
        // 桌面更新可能先让读取循环返回。余下的同包通知仍属于此刻的订阅。
        _packetArrived = Stopwatch.GetTimestamp();
        _packetInbox = notifications?.Invoke();
    }

    private async Task ReadExactlyAsync(int length, byte[]? destination, CancellationToken token)
    {
        var offset = 0;
        while (offset < length)
        {
            token.ThrowIfCancellationRequested();
            if (_remaining.IsEmpty) await FillAsync(token);
            var size = Math.Min(length - offset, _remaining.Length);
            if (destination != null) _remaining[..size].CopyTo(destination.AsMemory(offset));
            _remaining = _remaining[size..];
            offset += size;
        }
    }
}
