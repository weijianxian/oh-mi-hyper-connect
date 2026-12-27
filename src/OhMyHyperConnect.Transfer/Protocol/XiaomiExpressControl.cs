// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiExpressControl(IXiaomiMediaChannel media)
{
    private const int MaxControlMessageBytes = 16 * 1024 * 1024;
    private const int MaxOfferRepeats = 3;
    private readonly Channel<XiaomiExpressEvent> _events =
        Channel.CreateBounded<XiaomiExpressEvent>(new BoundedChannelOptions(4)
        {
            SingleReader = true,
            SingleWriter = true,
        });
    private int _serial;
    private volatile bool _offerAccepted;
    private byte[]? _offerHash;
    private int _ignoredOffers;

    internal int? RequestId { get; set; }
    internal int NextSerial() => _serial++;

    // Keep listening for remote cancellation while the user is deciding or TCP is busy.
    internal async Task RunAsync(Func<CancellationToken, Task> transfer, CancellationToken cancellationToken)
    {
        using var stop = new CancellationTokenSource();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ExceptionDispatchInfo? peerError = null;

        async Task ReadControlAsync()
        {
            try
            {
                while (true)
                {
                    var message = await ReadMessageAsync(stop.Token);
                    if (message is null || message.Kind == XiaomiExpressEventKind.Other) continue;
                    if (!_events.Writer.TryWrite(message))
                        throw new InvalidDataException("对端发送了过多未处理的控制消息。");
                    // 对端可能在完成回执后立即关闭通道。交由发送方校验回执，避免下一次读取取消它。
                    if (message is { Kind: XiaomiExpressEventKind.Bytes, Id: XiaomiLyraProtocol.CompleteResponseTag })
                        return;
                }
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                peerError = ExceptionDispatchInfo.Capture(error);
                await active.CancelAsync();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        var reader = ReadControlAsync();
        try
        {
            await transfer(active.Token);
        }
        catch (Exception error)
        {
            if (!cancellationToken.IsCancellationRequested) peerError?.Throw();
            if (RequestId is int id && error is not TransferDeclinedException)
                await TryCancelAsync(id);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            await stop.CancelAsync();
            await reader;
        }
    }

    private async Task<XiaomiExpressEvent?> ReadMessageAsync(CancellationToken cancellationToken)
    {
        var current = XiaomiMiExpress.Decode(await media.ReceiveAsync(cancellationToken));
        if (current.Kind != XiaomiExpressEventKind.Bytes) return current;

        var acceptedAtStart = _offerAccepted;
        using var fragments = new MemoryStream();
        var serial = current.Serial;
        while (true)
        {
            if (current.Kind != XiaomiExpressEventKind.Bytes || current.Serial != serial)
                throw new InvalidDataException("互传控制分片次序错误。");
            if (fragments.Length + current.Data.Length > MaxControlMessageBytes)
                throw new InvalidDataException("互传控制消息过长。");
            fragments.Write(current.Data);
            if (current.Value == 1) break;
            current = XiaomiMiExpress.Decode(await media.ReceiveAsync(cancellationToken));
        }

        var envelopeBytes = fragments.GetBuffer().AsSpan(0, (int)fragments.Length);
        var envelope = FileSendEnvelope.Parser.ParseFrom(envelopeBytes);
        if (envelope.Tag is 3 or 4) throw new RemoteCancelledException();
        if (envelope.Tag == 1 && _ignoredOffers < MaxOfferRepeats)
        {
            // 只比较本通道重组后的完整信封，包含任务标识、文件顺序和未知字段。
            // 跳过重发时不入队、不再次应答，也不重置当前等待期限。
            var hash = SHA256.HashData(envelopeBytes);
            if (_offerHash is null) _offerHash = hash;
            else if (acceptedAtStart && hash.AsSpan().SequenceEqual(_offerHash))
            {
                _ignoredOffers++;
                return null;
            }
        }
        return current with { Id = envelope.Tag, Data = envelope.Body.ToByteArray() };
    }

    internal Task RespondToOfferAsync(int requestId, bool accept, CancellationToken cancellationToken)
    {
        // 对端可能在本机等候控制帧的传输确认期间重发清单。
        _offerAccepted = accept;
        return SendBytesAsync(XiaomiLyraProtocol.EncodeFileRequestResponse(requestId, accept), cancellationToken);
    }

    internal async Task<XiaomiExpressEvent> WaitAsync(
        XiaomiExpressEventKind kind, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var message = await _events.Reader.ReadAsync(deadline.Token);
        if (message.Kind != kind) throw new InvalidDataException("互传消息次序错误。");
        return message;
    }

    internal async Task<byte[]> WaitEnvelopeAsync(
        int tag, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var message = await WaitAsync(XiaomiExpressEventKind.Bytes, timeout, cancellationToken);
        if (message.Id != tag) throw new InvalidDataException("文件传输回执类型错误。");
        return message.Data;
    }

    internal async Task SendBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        // Keep each fragment below the SDK's 16-bit frame length.
        const int segmentSize = 48 * 1024;
        var serial = NextSerial();
        do
        {
            var count = Math.Min(bytes.Length, segmentSize);
            await SendRawAsync(
                XiaomiMiExpress.Bytes(serial, bytes.Span[..count], more: count < bytes.Length),
                cancellationToken);
            bytes = bytes[count..];
        } while (!bytes.IsEmpty);
    }

    internal async Task SendRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MiExpressTransfer.IdleTimeout);
        await media.SendAsync(bytes, timeout.Token);
    }

    private async Task TryCancelAsync(int requestId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await SendBytesAsync(XiaomiLyraProtocol.EncodeCancelRequest(requestId), timeout.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            ObjectDisposedException or System.Net.Sockets.SocketException or ChannelClosedException)
        {
            // A disconnected peer cannot acknowledge the cancellation.
        }
    }
}
