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
            var jobId = Guid.NewGuid().ToString();
            var total = files.Sum(file => file.Size);
            var request = XiaomiLyraProtocol.EncodeFileRequest(
                requestId, deviceName, jobId,
                files.Select(file => new XiaomiWireFile(file.Name, (ulong)file.Size, file.Id,
                    Convert.ToHexStringLower(file.Sha256), file.MimeType)));
            await control.SendBytesAsync(request, token);
            report(new TransferProgress(TransferPhase.WaitingForConfirmation, 0, total)
            {
                PreparedFiles = files.Select(file => new TransferFile(file.Name, file.Size)).ToArray()
            });
            var response = FileSendRequestResponseBody.Parser.ParseFrom(
                await control.WaitEnvelopeAsync(2, OfferTimeout, token));
            CheckRequestId(requestId, response.RequestId);
            if (response.RejectReason != 0) throw new TransferDeclinedException();
            var peerTaskId = response.TaskId;

            var progress = new ProgressReporter(total, report);
            var buffer = new byte[64 * 1024];
            for (int index = 0; index < files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                await SendFileAsync(control, lanes, files[index], index + 1, handshake.SupportsWlanMode3,
                    buffer, progress, token);
            }

            progress.Verifying();
            await control.SendBytesAsync(XiaomiLyraProtocol.EncodeCompleteRequest(), token);
            var receipt = FileSendCompleteResponseBody.Parser.ParseFrom(
                await control.WaitEnvelopeAsync(XiaomiLyraProtocol.CompleteResponseTag, IdleTimeout, token));
            CheckRequestId(requestId, receipt.RequestId);
            // 对端可省略任务号、回显本机 job_id，或沿用同意接收时分配的 task_id。
            if (peerTaskId.Length != 0 && receipt.TaskId.Length != 0 &&
                receipt.TaskId != peerTaskId && receipt.TaskId != jobId)
                throw new InvalidDataException("完成回执与本次传输任务不匹配。");
        }, cancellationToken);
    }

    private static async Task SendFileAsync(
        XiaomiExpressControl control, XiaomiExpressLanes lanes, XiaomiOutgoingFile file, int streamId,
        bool supportsWlanMode3, byte[] buffer, ProgressReporter progress, CancellationToken cancellationToken)
    {
        await using var source = file.OpenSource();
        progress.Begin(file.Name);
        await control.SendRawAsync(XiaomiMiExpress.StreamSend(
            control.NextSerial(), streamId, file.Size, file.Name, file.Id), cancellationToken);
        var begin = await control.WaitAsync(XiaomiExpressEventKind.Begin, IdleTimeout, cancellationToken);
        if (begin.Id != streamId)
            throw new InvalidDataException("对端确认的文件流标识不匹配。");
        var parallel = begin.Value switch
        {
            1 => false,
            2 => true,
            // WLAN 文件模式按绝对偏移顺序在首路发送，包括零长度 EOF。
            3 when supportsWlanMode3 => false,
            _ => throw new InvalidDataException("对端未正确确认文件传输通道。")
        };

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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
        if (begin.Value == 3 && !end.IsCanonicalStreamEnd)
            throw new InvalidDataException("文件传输结束回执格式无效。");
        if (end.Id != streamId || end.Value != 1)
            throw new InvalidDataException("对端未成功接收文件。");
    }

    internal static Task<IReadOnlyList<string>> ReceiveAsync(
        IXiaomiMediaChannel media, IPAddress localIp, IPAddress peerIp,
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken) =>
        ReceiveBatchAsync(media, localIp, peerIp, ReceiveDestination.FromFolder(confirm), report, cancellationToken);

    internal static async Task<IReadOnlyList<string>> ReceiveBatchAsync(
        IXiaomiMediaChannel media, IPAddress localIp, IPAddress peerIp,
        Func<IReadOnlyList<TransferFile>, Task<ReceiveDestination?>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        var saved = new List<string>();
        var control = new XiaomiExpressControl(media);
        try
        {
            await control.RunAsync(ReceiveCoreAsync, cancellationToken);
            return saved;
        }
        catch (IOException error) when (ReceiveSpaceReservation.IsDiskFull(error))
        {
            // 预检之后其他程序仍可能占用空间。
            throw new ReceiveSpaceException();
        }

        async Task ReceiveCoreAsync(CancellationToken token)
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
                await control.RespondToOfferAsync(offer.RequestId, accept: false, token);
                throw new TransferDeclinedException();
            }

            token.ThrowIfCancellationRequested();
            using var batch = destination.CreateNew ? ReceiveBatchFolder.Create(destination.Directory, token) : null;
            var directory = batch is null
                ? Directory.CreateDirectory(destination.Directory).FullName : destination.Directory;
            using var space = await ReceiveSpaceReservation.AcquireAsync(directory, batch != null, total, token);
            token.ThrowIfCancellationRequested();
            await control.RespondToOfferAsync(offer.RequestId, accept: true, token);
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
                var (path, savedFile) = await file.SaveWithReceiptAsync(directory, stream.Id, lanes.ReadAsync,
                    count =>
                    {
                        space?.Written(count);
                        progress.Advance(count);
                    }, () =>
                    {
                        space?.Flushed();
                        if (remaining.Count == 0) progress.Verifying();
                    }, token);
                // 提交成功后先记录路径和可核实的身份，再处理取消或发送结束应答。
                batch?.Keep();
                saved.Add(path);
                progress.Saved(path, savedFile, remaining.Count == 0);
                await control.SendRawAsync(
                    XiaomiMiExpress.StreamEnd(control.NextSerial(), stream.Id), token);
            }

            // The sender initiates completion with tag 7. Only the receiver sends tag 8.
            var complete = FileSendCompleteRequestBody.Parser.ParseFrom(await control.WaitEnvelopeAsync(
                XiaomiLyraProtocol.CompleteRequestTag, IdleTimeout, token));
            if (complete.JobId.Length != 0 && complete.JobId != offer.JobId)
                throw new InvalidDataException("完成请求与文件清单不符。");
            // 同一任务的完成请求可以独立编号。只有明确匹配的 job_id 才能关联新编号。
            if (string.IsNullOrWhiteSpace(complete.JobId))
                CheckRequestId(offer.RequestId, complete.RequestId);
            lanes.CheckFinished();
            var responseId = complete.RequestId == 0 ? offer.RequestId : complete.RequestId;
            await control.SendBytesAsync(XiaomiLyraProtocol.EncodeCompleteResponse(responseId), token);
        }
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

        internal void Saved(string path, ReceivedFile? savedFile, bool last) =>
            Update(last ? TransferPhase.Verifying : TransferPhase.Transferring, path, savedFile);

        private void Update(TransferPhase phase, string? savedPath = null, ReceivedFile? savedFile = null)
        {
            _lastUpdate = Environment.TickCount64;
            report(new TransferProgress(phase, _done, total, _name)
            {
                SavedPath = savedPath,
                SavedFile = savedFile
            });
        }
    }
}
