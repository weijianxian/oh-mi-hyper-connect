namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>仅在已认证的剪贴板通道切换到 SDK FILE 时使用，与普通 BYTES 串行读取。</summary>
internal interface IXiaomiClipboardMedia
{
    XiaomiClipboardPackets? ClipboardPackets { get; }
}

internal sealed partial class XiaomiMediaClient
{
    internal XiaomiClipboardPackets OpenClipboardPackets(CancellationToken closed) =>
        new(_reader, _key, _send, _link.SendAsync, _link.ReceiveAsync, closed);
}

internal sealed partial class XiaomiMediaServer
{
    internal XiaomiClipboardPackets? OpenClipboardPackets(CancellationToken closed) =>
        _link is { } link ? new(_reader, _key, _send, link.SendAsync, link.ReceiveAsync, closed) : null;
}

internal sealed class XiaomiClipboardPackets(XiaomiLyraMedia.Reader reader, byte[] key, SemaphoreSlim sendGate,
    Func<ReadOnlyMemory<byte>, CancellationToken, bool, Task> send, Func<CancellationToken, Task<byte[]>> receive,
    CancellationToken closed)
{
    internal async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed);
        await sendGate.WaitAsync(request.Token);
        try
        {
            var encrypted = XiaomiLyraMedia.Encrypt(key, frame.Span);
            await send(encrypted, request.Token, true);
        }
        finally { sendGate.Release(); }
    }

    internal async Task<XiaomiSdkPacket> ReceiveAsync(CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed);
        while (true)
        {
            request.Token.ThrowIfCancellationRequested();
            var data = await receive(request.Token);
            var packet = reader.Read(key, data);
            if (packet == null || packet.Kind is 0 or 4) continue;
            // 内容请求被拒绝时手机会回 BYTES 失败信封，此时立即结束当前图片通道。
            if (packet.Kind is not (2 or 3)) throw new InvalidDataException("手机未提供剪贴板图片。");
            return packet;
        }
    }
}
