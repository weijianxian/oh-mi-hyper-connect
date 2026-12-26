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
    Func<ProtoHandshake?>? handshakeReply = null,
    Action<ulong, long>? prepareScreen = null)
{
    private const byte Mouse = 3;
    private const byte Input = 4;
    private const byte Screen = 5;
    private const byte Notification = 10;
    private const byte Command = 12;
    private const byte SimpleEvent = 18;
    private const byte AudioFocus = 46;
    private const byte MirrorPort = 55;
    private const int MaxPayload = 16 * 1024 * 1024;
    private const int MaxStatusPayload = 64 * 1024;
    private static readonly MessageParser<AudioFocusMsg> FocusParser =
        AudioFocusMsg.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<UpdateMirrorPort> PortParser =
        UpdateMirrorPort.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<RelayReceipt> EventParser =
        RelayReceipt.Parser.WithDiscardUnknownFields(true);
    private ReadOnlyMemory<byte> _remaining;
    private long _packetArrived;
    private bool _packetStandby;
    private ChannelWriter<XiaomiNotifications.Packet>? _packetInbox;
    private readonly Lock _standbyGate = new();
    private bool _standby;
    private Task? _pendingPacket;
    private TaskCompletionSource? _claim;

    internal static byte[] Open(ulong sessionId = 0)
    {
        var message = new ScreenCommandMsg { Command = 4 };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Command, message);
    }

    internal static byte[] PrepareResponse(ulong sessionId, bool accepted) =>
        Frame(SimpleEvent, new RelayReceipt { SessionId = sessionId, EventId = 17, Result = accepted ? 1 : 0 });

    // 主桌面的 screen_id 为零。HyperOS 的 proto2 约定省略零值和按键抬起的 down。
    internal static byte[] Key(ulong sessionId, ScreenKey key, bool down,
        ScreenKeyModifiers modifiers = ScreenKeyModifiers.None)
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
                ScreenKey.A => 29,
                ScreenKey.C => 31,
                ScreenKey.V => 50,
                ScreenKey.X => 52,
                ScreenKey.Y => 53,
                ScreenKey.Z => 54,
                ScreenKey.Enter => 66,
                ScreenKey.Backspace => 67,
                ScreenKey.PageUp => 92,
                ScreenKey.PageDown => 93,
                ScreenKey.Delete => 112,
                ScreenKey.MoveHome => 122,
                ScreenKey.MoveEnd => 123,
                ScreenKey.Insert => 124,
                ScreenKey.RecentApps => 187,
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            }
        };
        // Android 同时标记修饰键和对应的左侧按键，按下与抬起共用同一份状态。
        uint meta = 0;
        if ((modifiers & ScreenKeyModifiers.Shift) != 0) meta |= 0x0041;
        if ((modifiers & ScreenKeyModifiers.Control) != 0) meta |= 0x3000;
        if (meta != 0) data.Meta = meta;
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

    internal static byte[] Pointer(ulong sessionId, ScreenPointerAction action, ScreenPoint position,
        ScreenPointerButton button = ScreenPointerButton.Left)
    {
        var message = new MouseInputMsg();
        if (sessionId != 0) message.SessionId = sessionId;
        if (position.X != 0) message.X = position.X;
        if (position.Y != 0) message.Y = position.Y;
        var right = button == ScreenPointerButton.Right;
        switch (action)
        {
            case ScreenPointerAction.Press:
            case ScreenPointerAction.Drag:
                if (action == ScreenPointerAction.Drag) message.Action = 5;
                else if (right) message.Action = 2;
                message.State = right ? 512u : 1u;
                break;
            case ScreenPointerAction.Release:
                message.Action = right ? 3u : 1u;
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

    internal Task<IMessage> ListenAsync(CancellationToken token)
    {
        _standby = true;
        return ReadControlAsync(token);
    }

    internal async Task ClaimAsync(Task reader, CancellationToken token)
    {
        Task ready;
        lock (_standbyGate)
        {
            // 已在等待下一包，可直接用这次读取接收 OPEN 的首个应答。
            if (_pendingPacket is { IsCompleted: false })
            {
                _standby = false;
                return;
            }
            // 握手应答可能暂停读取。让原读循环按备用状态处理积压的独立包，直至再次挂起。
            _claim = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ready = _claim.Task;
        }
        var completed = await Task.WhenAny(ready, reader).WaitAsync(token);
        await completed;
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
            var frameStarted = _packetArrived;
            var inbox = _remaining.Span[0] == Notification ? _packetInbox : null;
            var relay = CaptureRelay(_remaining.Span[0]);
            bool standby = _packetStandby;
            await ReadExactlyAsync(header.Length, header, token);
            var length = PayloadLength(header);
            if (standby && header[0] != 0 && MediaTrace.Log.IsEnabled())
                MediaTrace.Log.Packet($"CAST standby <- type={header[0]} bytes={length}");
            if (header[0] == SimpleEvent && length is > 0 and <= 64)
            {
                var data = new byte[length];
                try
                {
                    await ReadExactlyAsync(length, data, token);
                    var message = EventParser.ParseFrom(data);
                    if (message.EventId != 16) continue;
                    // 事件 16 的字段 4 为请求原因，1 是应用接力，2 才是共享整屏。
                    var valid = message.CalculateSize() == length && HasValidVarints(data);
                    MediaTrace.Log.Packet($"CAST <- prepare desktop={message.Result == 2} app={message.Result == 1} standby={standby} valid={valid}");
                    if (valid && standby && message.Result == 2) prepareScreen?.Invoke(message.SessionId, frameStarted);
                }
                catch (InvalidProtocolBufferException) { }
                finally { CryptographicOperations.ZeroMemory(data); }
                continue;
            }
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
                new XiaomiNotifications.Packet(data, IsCast: true) { Arrived = frameStarted }.WriteTo(inbox);
                continue;
            }
            if (!standby && (header[0] is AudioFocus or MirrorPort) && length <= MaxStatusPayload)
            {
                var data = new byte[length];
                try
                {
                    await ReadExactlyAsync(length, data, token);
                    if (ReadStatus(header[0], data) is { } status) return status;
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

    // 对只有 varint 的帧，捕获第十字节溢出后重编码长度仍相同的情况。
    private static bool HasValidVarints(ReadOnlySpan<byte> data)
    {
        var continuationBytes = 0;
        foreach (var value in data)
        {
            if (continuationBytes == 9 && value != 1) return false;
            continuationBytes = value >= 0x80 ? continuationBytes + 1 : 0;
        }
        return continuationBytes == 0;
    }

    private static IMessage? ReadStatus(byte type, byte[] data)
    {
        try
        {
            if (type == MirrorPort)
            {
                var port = PortParser.ParseFrom(data);
                // 仅接受三个已知标量。字段重复、线类型错误或 uint32 截断都会使重编码后的长度缩短。
                if (port.ScreenId != 0 || port.SessionId == 0 || port.Port is 0 or > ushort.MaxValue ||
                    port.CalculateSize() != data.Length || !HasValidVarints(data)) return null;
                return port;
            }
            var focus = FocusParser.ParseFrom(data);
            // 每台设备只开主桌面，只处理媒体通道的状态回报。
            return focus.ScreenId == 0 && focus.ChannelType == 0 && focus.UpdateFlag == 0 ? focus : null;
        }
        catch (InvalidProtocolBufferException)
        {
            // 可选状态帧损坏时仍能继续接收同一通道上的类型 5 和通知。
            return null;
        }
    }

    private async Task FillAsync(CancellationToken token)
    {
        var packet = channel.ReceiveAsync(token);
        lock (_standbyGate)
        {
            if (_standby && !packet.IsCompleted)
            {
                _pendingPacket = packet;
                if (_claim != null)
                {
                    _standby = false;
                    _claim.TrySetResult();
                }
            }
        }
        _remaining = await packet;
        if (_remaining.IsEmpty) throw new EndOfStreamException("投屏控制通道已关闭。");
        // 领取备用通道时，已到达的半帧和同包剩余帧都不能分配本次投屏的端口。
        lock (_standbyGate)
        {
            _pendingPacket = null;
            _packetStandby = _standby;
        }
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
