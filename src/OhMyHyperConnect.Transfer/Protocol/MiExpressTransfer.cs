// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Net;
using System.Security.Cryptography;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class MiExpressTransfer
{
    internal const int MaxFileCount = 1000;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(90);

    internal static Task SendAsync(
        IXiaomiMediaChannel media, IPAddress localIp, IPAddress peerIp, string deviceName,
        IReadOnlyList<XiaomiOutgoingFile> files, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        var control = new XiaomiExpressControl(media);
        return control.RunAsync(async token =>
        {
            var handshake = await control.WaitAsync(
                XiaomiExpressEventKind.Handshake, TimeSpan.FromSeconds(15), token);
            if (handshake.Value is <= 0 or > ushort.MaxValue ||
                handshake.Length is < 1 or > 32 || handshake.Data.Length != 16)
                throw new InvalidDataException("对端返回了无效的传输通道参数。");

            await using var lanes = await XiaomiExpressLanes.ConnectAsync(
                localIp, peerIp, (ushort)handshake.Value, (int)handshake.Length, handshake.Data, token);

            int requestId = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            control.RequestId = requestId;
            var total = files.Sum(file => file.Size);
            var request = XiaomiLyraProtocol.EncodeFileRequest(
                requestId, deviceName, Guid.NewGuid().ToString(),
                files.Select(file => new XiaomiWireFile(file.Name, (ulong)file.Size, file.Id,
                    Convert.ToHexStringLower(file.Sha256), file.MimeType)));
            await control.SendBytesAsync(request, token);
            report(new TransferProgress(TransferPhase.WaitingForConfirmation, 0, total));
            var response = FileSendRequestResponseBody.Parser.ParseFrom(
                await control.WaitEnvelopeAsync(2, OfferTimeout, token));
            CheckRequestId(requestId, response.RequestId);
            if (response.RejectReason != 0) throw new TransferDeclinedException();

            var progress = new ProgressReporter(total, report);
            var buffer = new byte[64 * 1024];
            for (int index = 0; index < files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                await SendFileAsync(control, lanes, files[index], index + 1, buffer, progress, token);
            }

            progress.Verifying();
            await control.SendBytesAsync(XiaomiLyraProtocol.EncodeCompleteRequest(), token);
            var receipt = FileSendCompleteResponseBody.Parser.ParseFrom(
                await control.WaitEnvelopeAsync(XiaomiLyraProtocol.CompleteResponseTag, IdleTimeout, token));
            CheckRequestId(requestId, receipt.RequestId);
        }, cancellationToken);
    }

    private static async Task SendFileAsync(
        XiaomiExpressControl control, XiaomiExpressLanes lanes, XiaomiOutgoingFile file, int streamId,
        byte[] buffer, ProgressReporter progress, CancellationToken cancellationToken)
    {
        await using var source = file.OpenSource();
        progress.Begin(file.Name);
        await control.SendRawAsync(XiaomiMiExpress.StreamSend(
            control.NextSerial(), streamId, file.Size, file.Name, file.Id), cancellationToken);
        var begin = await control.WaitAsync(XiaomiExpressEventKind.Begin, IdleTimeout, cancellationToken);
        if (begin.Id != streamId || begin.Value is not (1 or 2))
            throw new InvalidDataException("对端未正确确认文件传输通道。");

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var parallel = begin.Value == 2;
        long offset = 0;
        while (offset < file.Size)
        {
            idle.CancelAfter(IdleTimeout);
            int length = (int)Math.Min(file.Size - offset, buffer.Length);
            int count = await source.ReadAsync(buffer.AsMemory(0, length), idle.Token);
            if (count == 0) throw new EndOfStreamException("待发送文件已截断。");
            digest.AppendData(buffer, 0, count);
            await lanes.SendAsync(parallel, streamId, offset, buffer.AsMemory(0, count), idle.Token);
            offset += count;
            progress.Advance(count);
        }
        if (source.Length != file.Size || !digest.GetHashAndReset().AsSpan().SequenceEqual(file.Sha256))
            throw new IOException("待发送文件在传输过程中发生更改。");

        idle.CancelAfter(IdleTimeout);
        await lanes.SendAsync(parallel, streamId, offset, ReadOnlyMemory<byte>.Empty, idle.Token);
        var end = await control.WaitAsync(XiaomiExpressEventKind.End, IdleTimeout, cancellationToken);
        if (end.Id != streamId || end.Value != 1)
            throw new InvalidDataException("对端未成功接收文件。");
    }

    internal static async Task<IReadOnlyList<string>> ReceiveAsync(
        IXiaomiMediaChannel media, IPAddress localIp, IPAddress peerIp,
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        var saved = new List<string>();
        var control = new XiaomiExpressControl(media);
        await control.RunAsync(async token =>
        {
            const byte laneCount = 8;
            var key = RandomNumberGenerator.GetBytes(16);
            await using var lanes = XiaomiExpressReceiveLanes.Bind(localIp, peerIp, key, laneCount);
            await control.SendRawAsync(
                XiaomiMiExpress.Handshake((ushort)lanes.Port, laneCount, key), token);

            var offer = FileSendRequestBody.Parser.ParseFrom(await control.WaitEnvelopeAsync(1, IdleTimeout, token));
            control.RequestId = offer.RequestId;
            var remaining = ParseManifest(offer);
            var files = remaining.Values.Select(item => item.FileInfo).ToArray();
            var total = files.Sum(file => file.Size);
            var destination = await confirm(files).WaitAsync(token);
            if (destination is null)
            {
                await control.SendBytesAsync(
                    XiaomiLyraProtocol.EncodeFileRequestResponse(offer.RequestId, accept: false), token);
                throw new TransferDeclinedException();
            }

            token.ThrowIfCancellationRequested();
            var directory = Directory.CreateDirectory(destination).FullName;
            await control.SendBytesAsync(
                XiaomiLyraProtocol.EncodeFileRequestResponse(offer.RequestId, accept: true), token);
            await lanes.WaitConnectedAsync(token);

            var progress = new ProgressReporter(total, report);
            var streamIds = new HashSet<int>();
            while (remaining.Count > 0)
            {
                var stream = await control.WaitAsync(XiaomiExpressEventKind.Send, IdleTimeout, token);
                if (!streamIds.Add(stream.Id) || !remaining.Remove(stream.Tag, out var file))
                    throw new InvalidDataException("收到清单以外的文件或重复的文件流。");
                if (stream.Length != -1 && stream.Length != file.FileInfo.Size)
                    throw new InvalidDataException("文件流大小与清单不符。");

                progress.Begin(file.FileInfo.Name);
                await control.SendRawAsync(
                    XiaomiMiExpress.StreamBegin(control.NextSerial(), stream.Id, 2), token);
                var path = await file.SaveAsync(directory, stream.Id, lanes.ReadAsync,
                    progress.Advance, () =>
                    {
                        if (remaining.Count == 0) progress.Verifying();
                    }, token);
                saved.Add(path);
                await control.SendRawAsync(
                    XiaomiMiExpress.StreamEnd(control.NextSerial(), stream.Id), token);
            }

            // The sender initiates completion with tag 7. Only the receiver sends tag 8.
            var complete = FileSendCompleteRequestBody.Parser.ParseFrom(await control.WaitEnvelopeAsync(
                XiaomiLyraProtocol.CompleteRequestTag, IdleTimeout, token));
            CheckRequestId(offer.RequestId, complete.RequestId);
            if (complete.JobId.Length != 0 && complete.JobId != offer.JobId)
                throw new InvalidDataException("完成请求与文件清单不符。");
            lanes.CheckFinished();
            await control.SendBytesAsync(XiaomiLyraProtocol.EncodeCompleteResponse(offer.RequestId), token);
        }, cancellationToken);
        return saved;
    }

    internal static Dictionary<string, IncomingFile> ParseManifest(FileSendRequestBody request)
    {
        if (request.Files.Count is 0 or > MaxFileCount)
            throw new InvalidDataException("接收清单的文件数量无效。");

        var files = new Dictionary<string, IncomingFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in request.Files)
        {
            var file = new IncomingFile(entry);
            if (!files.TryAdd(entry.Id, file)) throw new InvalidDataException("接收清单包含重复的文件标识。");
            if (file.FileInfo.Size > long.MaxValue - total) throw new InvalidDataException("文件总大小超出范围。");
            total += file.FileInfo.Size;
        }
        return files;
    }

    private static void CheckRequestId(int expected, int actual)
    {
        // Some HyperOS releases omit the optional request_id on replies.
        if (actual != 0 && actual != expected)
            throw new InvalidDataException("对端确认的传输请求不匹配。");
    }

    private sealed class ProgressReporter(long total, Action<TransferProgress> report)
    {
        private string _name = "";
        private long _done;
        private long _lastUpdate;

        internal void Begin(string name)
        {
            _name = name;
            Update(TransferPhase.Transferring);
        }

        internal void Advance(int count)
        {
            _done += count;
            if (_done == total || Environment.TickCount64 - _lastUpdate >= 100)
                Update(TransferPhase.Transferring);
        }

        internal void Verifying() => Update(TransferPhase.Verifying);

        private void Update(TransferPhase phase)
        {
            _lastUpdate = Environment.TickCount64;
            report(new TransferProgress(phase, _done, total, _name));
        }
    }
}
