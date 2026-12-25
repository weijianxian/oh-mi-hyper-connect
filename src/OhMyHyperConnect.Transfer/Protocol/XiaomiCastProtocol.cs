// CAST 桌面帧参考 HyperClix 37d8b46 (MIT) hyperclix-proto/src/messages/mirror.rs。
using System.Buffers.Binary;
using Google.Protobuf;
using Hyperclix.Proto.Mirror;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiCastProtocol(IXiaomiMediaChannel channel)
{
    private const byte Screen = 5;
    private const byte Command = 12;
    private const int MaxPayload = 16 * 1024 * 1024;
    private ReadOnlyMemory<byte> _remaining;

    internal static byte[] Open() => Frame(Command, new ScreenCommandMsg { Command = 4 });

    internal static byte[] Acknowledge(ulong sessionId)
    {
        var message = new ScreenAckMsg { UpdateFlag = 1 };
        if (sessionId != 0) message.SessionId = sessionId;
        return Frame(Screen, message);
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

    internal async Task<ScreenUpdate> ReadDesktopAsync(CancellationToken token)
    {
        // 一个 SDK 数据包可含多个 CAST 帧。帧头和正文均可能跨包。
        var header = new byte[5];
        while (true)
        {
            await ReadExactlyAsync(header.Length, header, token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
            if (length is < 0 or > MaxPayload)
                throw new InvalidDataException("投屏控制帧长度无效。");
            if (length == 0) continue;
            if (header[0] != Screen)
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

    private async Task ReadExactlyAsync(int length, byte[]? destination, CancellationToken token)
    {
        var offset = 0;
        while (offset < length)
        {
            token.ThrowIfCancellationRequested();
            if (_remaining.IsEmpty)
            {
                _remaining = await channel.ReceiveAsync(token);
                if (_remaining.IsEmpty) throw new EndOfStreamException("投屏控制通道已关闭。");
            }
            var size = Math.Min(length - offset, _remaining.Length);
            if (destination != null) _remaining[..size].CopyTo(destination.AsMemory(offset));
            _remaining = _remaining[size..];
            offset += size;
        }
    }
}
