using System.Buffers;
using System.Text.Unicode;
using Google.Protobuf;
using Hyperclix.Proto.Mirror;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiCastProtocol
{
    private const byte Handshake = 1;
    private const int MaxHandshakePayload = 16 * 1024;
    private static readonly MessageParser<ProtoHandshake> HandshakeParser =
        ProtoHandshake.Parser.WithDiscardUnknownFields(true);
    private bool _handshakeAnswered;

    private bool NeedsHandshake(int length) => !_handshakeAnswered && length is > 0 and <= MaxHandshakePayload;

    // 只有入站 CAST 提供应答。沿用同一读循环，领取备用通道时不重置半帧和应答状态。
    private async ValueTask<bool> ReadHandshakeAsync(byte[] header, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 完整帧直接消费当前缓冲。重复帧和过大帧不分配正文，也不重新解析。
        if (_remaining.Length >= header.Length)
        {
            var length = PayloadLength(_remaining.Span);
            if (length <= _remaining.Length - header.Length)
            {
                var data = _remaining.Slice(header.Length, length);
                _remaining = _remaining[(header.Length + length)..];
                return NeedsHandshake(length) && IsHandshake(data.Span);
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await ReadExactlyAsync(header.Length, header, deadline.Token);
            var length = PayloadLength(header);
            if (!NeedsHandshake(length))
            {
                await ReadExactlyAsync(length, null, deadline.Token);
                return false;
            }

            var payload = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await ReadExactlyAsync(length, payload, deadline.Token);
                return IsHandshake(payload.AsSpan(0, length));
            }
            finally { ArrayPool<byte>.Shared.Return(payload, clearArray: true); }
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // 半帧超时后无法确定下一帧的起点。
            throw new InvalidDataException("接收投屏握手帧超时。", error);
        }
    }

    private async Task ReplyHandshakeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _handshakeAnswered = true;
        var reply = handshakeReply?.Invoke();
        if (reply == null) return;

        // 只排入当前通道的可靠发送队列。即使入队后超时，也不重复应答。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try { await channel.SendAsync(Frame(Handshake, reply), deadline.Token, waitForAck: false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // 发送队列繁忙时继续处理后续桌面、通知和接力帧。
        }
    }

    private static bool IsHandshake(ReadOnlySpan<byte> payload)
    {
        try
        {
            var peer = HandshakeParser.ParseFrom(payload);
            // 空消息、仅含未知字段或仅有端口的载荷不足以识别握手。
            return (peer.ControlVersion != 0 || peer.AppVersion != 0) && peer.FileServerPort <= ushort.MaxValue &&
                (!peer.Os.IsEmpty || !peer.DeviceName.IsEmpty || !peer.DeviceId.IsEmpty) &&
                IsHandshakeText(peer.Os) && IsHandshakeText(peer.DeviceName) && IsHandshakeText(peer.DeviceId);
        }
        catch (InvalidProtocolBufferException) { return false; }
    }

    private static bool IsHandshakeText(ByteString value) =>
        value.IsEmpty || Utf8.IsValid(value.Span) && !value.Span.Contains((byte)0) &&
        !string.IsNullOrWhiteSpace(value.ToStringUtf8());
}
