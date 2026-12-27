using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class MiExpressTransferTests : IDisposable
{
    private static readonly IPAddress Loopback = IPAddress.Loopback;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("omhc-loopback-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _deadline.Token;
    private string Destination => Path.Combine(_directory.FullName, "接收");

    public void Dispose()
    {
        _deadline.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestMethod]
    public async Task EncryptedKcpAndEightTcpLanesTransferMultipleFiles()
    {
        var files = await PrepareAsync(("短片.mp4", 4 * 1024 * 1024 + 17), ("空白.txt", 0), ("照片.jpg", 63));
        Directory.CreateDirectory(Destination);
        var existing = Path.Combine(Destination, "短片.mp4");
        await File.WriteAllTextAsync(existing, "保留原件", Token);
        var sending = new List<TransferProgress>();
        var receiving = new List<TransferProgress>();
        var confirmations = 0;

        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback,
                offered =>
                {
                    confirmations++;
                    CollectionAssert.AreEqual(files.Select(f => new TransferFile(f.Name, f.Size)).ToArray(),
                        offered.ToArray());
                    return Task.FromResult<string?>(Destination);
                }, receiving.Add, Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "电脑", files, sending.Add, Token);
            await Task.WhenAll(send, receive);
            var saved = await receive;
            Assert.AreEqual(files.Count, saved.Count);
            Assert.AreEqual("短片 (1).mp4", Path.GetFileName(saved[0]));
            Assert.AreEqual("空白.txt", Path.GetFileName(saved[1]));
            for (int i = 0; i < files.Count; i++)
            {
                await using var input = File.OpenRead(saved[i]);
                Assert.AreEqual(files[i].Size, input.Length);
                CollectionAssert.AreEqual(files[i].Sha256, await SHA256.HashDataAsync(input, Token));
            }
        });

        Assert.AreEqual(1, confirmations);
        Assert.AreEqual("保留原件", await File.ReadAllTextAsync(existing, Token));
        Assert.AreEqual(4, Directory.GetFiles(Destination).Length);
        Assert.AreEqual(TransferPhase.WaitingForConfirmation, sending[0].Phase);
        foreach (var history in new[] { sending, receiving })
        {
            Assert.IsTrue(history.Any(row => row.Phase == TransferPhase.Transferring));
            Assert.AreEqual(TransferPhase.Verifying, history[^1].Phase);
            Assert.AreEqual(files.Sum(f => f.Size), history[^1].BytesTransferred);
            Assert.AreEqual(history[^1].TotalBytes, history[^1].BytesTransferred);
            Assert.IsTrue(history.Select(p => p.BytesTransferred).SequenceEqual(
                history.Select(p => p.BytesTransferred).Order()));
        }
    }

    [TestMethod]
    public async Task UnsafeManifestIsRejectedBeforeAutomaticAcceptance()
    {
        var file = (await PrepareAsync(("原件.txt", 32))).Single() with { Name = "name:stream" };
        var offered = false;
        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback, _ =>
            {
                offered = true;
                return Task.FromResult<string?>(Destination);
            }, _ => { }, Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", [file], _ => { }, Token);
            await Task.WhenAll(
                Assert.ThrowsExactlyAsync<InvalidDataException>(() => receive),
                Assert.ThrowsExactlyAsync<RemoteCancelledException>(() => send));
        });
        Assert.IsFalse(offered);
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public async Task DecliningAnOfferStopsBothPeersBeforeDiskAccess()
    {
        var files = await PrepareAsync(("拒收.bin", 1024));
        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback,
                _ => Task.FromResult<string?>(null), _ => { }, Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, Token);
            await Task.WhenAll(
                Assert.ThrowsExactlyAsync<TransferDeclinedException>(() => receive),
                Assert.ThrowsExactlyAsync<TransferDeclinedException>(() => send));
        });
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public async Task SenderCancellationClosesPendingConfirmation()
    {
        using var sender = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var files = await PrepareAsync(("取消.bin", 512));
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback, _ =>
            {
                sender.Cancel();
                return pending.Task;
            }, _ => { }, Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, sender.Token);
            await Task.WhenAll(
                Assert.ThrowsExactlyAsync<RemoteCancelledException>(() => receive),
                Assert.ThrowsAsync<OperationCanceledException>(() => send));
        });
        pending.SetResult(Destination);
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public async Task ReceiverCancellationKeepsPublishedFilesAndRemovesPartialData()
    {
        using var receiver = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var files = await PrepareAsync(("完成.bin", 153), ("中止.bin", 2 * 1024 * 1024));
        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback,
                _ => Task.FromResult<string?>(Destination),
                row =>
                {
                    if (row.CurrentFile == files[1].Name && row.BytesTransferred > files[0].Size)
                        receiver.Cancel();
                }, receiver.Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, Token);
            await Task.WhenAll(
                Assert.ThrowsAsync<OperationCanceledException>(() => receive),
                Assert.ThrowsExactlyAsync<RemoteCancelledException>(() => send));
        });
        var saved = Directory.GetFiles(Destination);
        Assert.AreEqual(1, saved.Length);
        Assert.AreEqual(files[0].Name, Path.GetFileName(saved[0]));
        CollectionAssert.AreEqual(files[0].Sha256, SHA256.HashData(await File.ReadAllBytesAsync(saved[0], Token)));
    }

    [TestMethod]
    public async Task ClosingAfterCompletionDoesNotCancelTheQueuedReceipt()
    {
        await using var channel = new CompletedChannel();
        var control = new XiaomiExpressControl(channel);
        await control.RunAsync(async token =>
        {
            var receipt = await control.WaitEnvelopeAsync(XiaomiLyraProtocol.CompleteResponseTag,
                MiExpressTransfer.IdleTimeout, token);
            token.ThrowIfCancellationRequested();
            Assert.AreEqual(42, FileSendCompleteResponseBody.Parser.ParseFrom(receipt).RequestId);
        }, Token);
    }

    [TestMethod]
    public async Task CompletionReceiptMustMatchOriginalOffer()
    {
        var files = await PrepareAsync(("回执.txt", 17));
        await WithMediaAsync(async (client, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(new WrongReceiptChannel(server), Loopback, Loopback,
                _ => Task.FromResult<string?>(Destination), _ => { }, Token);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, Token);
            await Task.WhenAll(receive, Assert.ThrowsExactlyAsync<InvalidDataException>(() => send));
        });
    }

    [TestMethod]
    [DataRow("fixture-approved", "another", false)]
    [DataRow("fixture-approved", "fixture-approved", true)]
    [DataRow("fixture-approved", null, true)]
    [DataRow("fixture-approved", "", true)]
    [DataRow("", "another", true)]
    public async Task WlanCompletionChecksEstablishedPeerTaskWithoutRequestIds(
        string peerTaskId, string? receiptTaskId, bool valid)
    {
        var files = await PrepareAsync(("回执.txt", 0));
        await WithMediaAsync(async (client, phone) =>
        {
            var key = RandomNumberGenerator.GetBytes(16);
            await using var lanes = XiaomiExpressReceiveLanes.Bind(Loopback, Loopback, key, 1);
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, Token);
            await phone.SendAsync(XiaomiMiExpress.Handshake((ushort)lanes.Port, 1, key), Token);
            var offer = FileSendRequestBody.Parser.ParseFrom(await ReadEnvelopeAsync(phone, 1));
            await ReplyAsync(2, peerTaskId);
            var stream = XiaomiMiExpress.Decode(await phone.ReceiveAsync(Token));
            Assert.AreEqual(XiaomiExpressEventKind.Send, stream.Kind);
            await phone.SendAsync(XiaomiMiExpress.StreamBegin(0, stream.Id, 2), Token);
            var eof = await lanes.ReadAsync(Token);
            Assert.AreEqual(stream.Id, eof.Id);
            Assert.IsEmpty(eof.Data);
            await phone.SendAsync(XiaomiMiExpress.StreamEnd(0, stream.Id), Token);
            await ReadEnvelopeAsync(phone, 7);
            await ReplyAsync(8, receiptTaskId ?? offer.JobId);
            if (valid)
                await send;
            else
            {
                await ReadEnvelopeAsync(phone, 3);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => send);
            }

            Task ReplyAsync(int tag, string taskId)
            {
                // 按 WLAN 样本独立构造仅含字段 2 的短字符串，空值表示省略该字段。
                var id = System.Text.Encoding.UTF8.GetBytes(taskId);
                byte[] body = id.Length == 0 ? [] : [0x12, (byte)id.Length, .. id];
                var envelope = new FileSendEnvelope { Tag = tag, Body = ByteString.CopyFrom(body) };
                return phone.SendAsync(XiaomiMiExpress.Bytes(tag, envelope.ToByteArray()), Token);
            }
        });
    }

    [TestMethod]
    [DataRow(2, "fixture-job", true)]
    [DataRow(0, "", true)]
    [DataRow(1, "another-job", false)]
    [DataRow(2, "", false)]
    public async Task RepeatedOfferKeepsOneAdmissionAndOnlyTheSameJobCanRenumberCompletion(
        int requestId, string jobId, bool valid)
    {
        // 对照 xiaomi-interconnect 的 WLAN 样本，清单编号 1，逆序传两份文件，完成编号 2。
        await WithAcceptedOfferAsync(async (phone, lanes, offer) =>
        {
            await phone.SendAsync(XiaomiMiExpress.Bytes(1, offer), Token);
            var streamId = 0;
            foreach (var id in new[] { "b", "a" })
            {
                streamId++;
                await phone.SendAsync(XiaomiMiExpress.StreamSend(streamId, streamId, -1, id + ".txt", id), Token);
                var begin = XiaomiMiExpress.Decode(await phone.ReceiveAsync(Token));
                Assert.AreEqual(XiaomiExpressEventKind.Begin, begin.Kind);
                Assert.AreEqual(streamId, begin.Id);
                Assert.AreEqual(2, begin.Value);
                await lanes.SendAsync(true, streamId, 0, new byte[] { (byte)id[0] }, Token);
                await lanes.SendAsync(true, streamId, 1, ReadOnlyMemory<byte>.Empty, Token);
                var end = XiaomiMiExpress.Decode(await phone.ReceiveAsync(Token));
                Assert.AreEqual(XiaomiExpressEventKind.End, end.Kind);
                Assert.AreEqual(streamId, end.Id);
                Assert.AreEqual(1, end.Value);
                // 换分片边界和序号，在两个流之间、全部文件落盘后各重发一次。
                await phone.SendAsync(XiaomiMiExpress.Bytes(10 + streamId, offer.AsSpan(0, 8), more: true), Token);
                await phone.SendAsync(XiaomiMiExpress.Bytes(10 + streamId, offer.AsSpan(8)), Token);
            }

            var complete = requestId == 0 ? XiaomiLyraProtocol.EncodeCompleteRequest() : new FileSendEnvelope
            {
                Tag = 7,
                Body = new FileSendCompleteRequestBody { RequestId = requestId, JobId = jobId }.ToByteString()
            }.ToByteArray();
            await phone.SendAsync(XiaomiMiExpress.Bytes(20, complete), Token);
            var response = await ReadEnvelopeAsync(phone, valid ? 8 : 3);
            if (valid)
            {
                var receipt = FileSendCompleteResponseBody.Parser.ParseFrom(response);
                Assert.AreEqual(requestId == 0 ? 1 : requestId, receipt.RequestId);
                Assert.AreEqual("wifi", receipt.Action);
            }
        }, expectFailure: !valid);

        Assert.AreEqual(2, Directory.GetFiles(Destination).Length);
        foreach (var id in new[] { "a", "b" })
            Assert.AreEqual(id, await File.ReadAllTextAsync(Path.Combine(Destination, id + ".txt"), Token));
    }

    [TestMethod]
    [DataRow("another-job", "text/plain", 1)]
    [DataRow("fixture-job", "text/markdown", 1)]
    [DataRow("fixture-job", "text/plain", 4)]
    public async Task ChangedOrExcessiveOfferRepeatsFailBeforeAnyFile(string jobId, string mime, int copies)
    {
        await WithAcceptedOfferAsync(async (phone, _, offer) =>
        {
            var envelope = FileSendEnvelope.Parser.ParseFrom(offer);
            var request = FileSendRequestBody.Parser.ParseFrom(envelope.Body);
            request.JobId = jobId;
            request.Files[1].MimeType = mime;
            envelope.Body = request.ToByteString();
            for (var i = 1; i <= copies; i++)
                await phone.SendAsync(XiaomiMiExpress.Bytes(i, envelope.ToByteArray()), Token);
            await ReadEnvelopeAsync(phone, 3);
        }, expectFailure: true);
        Assert.IsEmpty(Directory.GetFiles(Destination));
    }

    [TestMethod]
    [DataRow(0, 1, 1, false)]
    [DataRow(0, 1, -1, false)]
    [DataRow(0, 2, 1, false)]
    [DataRow(2, 1, 1, false)]
    [DataRow(0, 1, 1, true)]
    public async Task WlanMode3RequiresCompatibleHandshakeAndMatchingStreamAcknowledgements(
        int usePrimary, int streamId, int endResult, bool duplicateStatus)
    {
        var files = await PrepareAsync(("传输.bin", 150_021));
        await WithMediaAsync(async (client, phone) =>
        {
            using var listener = new TcpListener(Loopback, 0);
            listener.Start();
            var key = RandomNumberGenerator.GetBytes(16);
            var handshake = XiaomiMiExpress.Handshake((ushort)((IPEndPoint)listener.LocalEndpoint).Port, 2, key);
            handshake[^1] = (byte)usePrimary;
            var send = MiExpressTransfer.SendAsync(client, Loopback, Loopback, "PC", files, _ => { }, Token);
            await phone.SendAsync(handshake, Token);
            using var first = await listener.AcceptTcpClientAsync(Token);
            using var second = await listener.AcceptTcpClientAsync(Token);
            var offer = FileSendRequestBody.Parser.ParseFrom(await ReadEnvelopeAsync(phone, 1));
            var accepted = XiaomiLyraProtocol.EncodeFileRequestResponse(offer.RequestId, true);
            await phone.SendAsync(XiaomiMiExpress.Bytes(0, accepted), Token);
            var stream = XiaomiMiExpress.Decode(await phone.ReceiveAsync(Token));
            Assert.AreEqual(XiaomiExpressEventKind.Send, stream.Kind);
            Assert.AreEqual(1, stream.Id);
            Assert.AreEqual(offer.Files[0].Id, stream.Tag);
            await phone.SendAsync(XiaomiMiExpress.StreamBegin(0, streamId, 3), Token);

            var permitted = usePrimary == 0 && streamId == stream.Id;
            if (permitted)
            {
                await VerifyOrderedWlanFileAsync(first.GetStream(), key, files[0]);
                var end = XiaomiMiExpress.StreamEnd(0, streamId);
                BinaryPrimitives.WriteInt32BigEndian(end.AsSpan(^4), endResult);
                if (duplicateStatus) end = WithDuplicateStatus(end, -1);
                await phone.SendAsync(end, Token);
            }
            if (permitted && endResult == 1 && !duplicateStatus)
            {
                await ReadEnvelopeAsync(phone, 7);
                var receipt = XiaomiLyraProtocol.EncodeCompleteResponse(offer.RequestId);
                await phone.SendAsync(XiaomiMiExpress.Bytes(1, receipt), Token);
                await send;
            }
            else
            {
                await ReadEnvelopeAsync(phone, 3);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => send);
            }
            Assert.AreEqual(0, first.Available);
            Assert.AreEqual(0, second.Available);
        });
    }

    [TestMethod]
    [DataRow(2, 3)]
    [DataRow(3, 2)]
    public void WlanStreamBeginRejectsConflictingModesInEitherOrder(int first, int last)
    {
        var begin = XiaomiMiExpress.StreamBegin(0, 1, first);
        var other = XiaomiMiExpress.StreamBegin(0, 1, last);
        byte[] roots = [.. begin, .. other];
        byte[] groups = [.. begin, .. other.AsSpan(10)];
        BinaryPrimitives.WriteInt32BigEndian(groups.AsSpan(4), groups.Length - 8);
        var fields = WithDuplicateStatus(other, first);
        Assert.ThrowsExactly<InvalidDataException>(() => XiaomiMiExpress.Decode(roots));
        Assert.ThrowsExactly<InvalidDataException>(() => XiaomiMiExpress.Decode(groups));
        Assert.ThrowsExactly<InvalidDataException>(() => XiaomiMiExpress.Decode(fields));
    }

    [TestMethod]
    public void WlanMode3RejectsByteStringInPlaceOfInt32Status()
    {
        var begin = XiaomiMiExpress.StreamBegin(0, 1, 3);
        BinaryPrimitives.WriteUInt16BigEndian(begin.AsSpan(^12), 5);
        Assert.ThrowsExactly<InvalidDataException>(() => XiaomiMiExpress.Decode(begin));
    }

    private static byte[] WithDuplicateStatus(byte[] reply, int firstStatus)
    {
        // 复制末尾的 12 字节状态字段，更新根节点和结构体长度，让两个状态各自完整。
        byte[] frame = [.. reply, .. reply.AsSpan(^12)];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), frame.Length - 8);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(14), frame.Length - 18);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(reply.Length - 4), firstStatus);
        return frame;
    }

    private async Task VerifyOrderedWlanFileAsync(NetworkStream stream, byte[] key, XiaomiOutgoingFile file)
    {
        // 独立按 WLAN Streamlet 样本核对流 1 的 66 字节 TLV 和大端尾长，包含空尾片。
        var description = Convert.FromHexString(
            "0101FFFF0000003A01000100010000000030" +
            "0005000000000000000300010000000400000001" +
            "000400020000000800000000000000000003000300000004000000000042");
        var source = await File.ReadAllBytesAsync(file.Path, Token);
        using var cipher = new AesGcm(key, 16);
        var header = new byte[10];
        var overhead = 12 + 16 + description.Length;
        var offset = 0;
        while (true)
        {
            await stream.ReadExactlyAsync(header, Token);
            CollectionAssert.AreEqual(new byte[6], header[..6]);
            var size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(6));
            Assert.IsTrue(size >= overhead && size <= overhead + 64 * 1024);
            var body = new byte[size];
            await stream.ReadExactlyAsync(body, Token);
            var plain = new byte[size - 28];
            cipher.Decrypt(body.AsSpan(0, 12), body.AsSpan(28), body.AsSpan(12, 16), plain);
            var count = plain.Length - description.Length;
            BinaryPrimitives.WriteInt64BigEndian(description.AsSpan(46), offset);
            BinaryPrimitives.WriteInt32BigEndian(description.AsSpan(62), count);
            CollectionAssert.AreEqual(description, plain[count..]);
            if (count == 0) break;
            Assert.IsTrue(source.AsSpan(offset, count).SequenceEqual(plain.AsSpan(0, count)));
            offset += count;
        }
        Assert.AreEqual(source.Length, offset);
    }

    [TestMethod]
    public async Task OversizedManifestUsesMultipleControlFrames()
    {
        var manifest = XiaomiLyraProtocol.EncodeFileRequest(42, "PC", "job",
            Enumerable.Range(0, 600).Select(i => new XiaomiWireFile(
                $"文件-{i:D4}.bin", 1, $"item-{i}", new string('a', 64), "application/octet-stream")));
        Assert.IsTrue(manifest.Length > ushort.MaxValue);
        await WithMediaAsync(async (client, server) =>
        {
            var writer = new XiaomiExpressControl(client);
            var reader = new XiaomiExpressControl(server);
            var receive = reader.RunAsync(async token =>
            {
                var payload = await reader.WaitEnvelopeAsync(1, TimeSpan.FromSeconds(10), token);
                var request = FileSendRequestBody.Parser.ParseFrom(payload);
                Assert.AreEqual(600, request.Files.Count);
                Assert.AreEqual("文件-0599.bin", request.Files[^1].Name);
            }, Token);
            await Task.WhenAll(receive, writer.SendBytesAsync(manifest, Token));
        });
    }

    private async Task WithAcceptedOfferAsync(
        Func<IXiaomiMediaChannel, XiaomiExpressLanes, byte[], Task> send, bool expectFailure)
    {
        var confirmations = 0;
        var offer = XiaomiLyraProtocol.EncodeFileRequest(1, "手机", "fixture-job",
            new[] { "a", "b" }.Select(id => new XiaomiWireFile(id + ".txt", 1, id,
                Convert.ToHexStringLower(SHA256.HashData(new byte[] { (byte)id[0] })), "text/plain")));
        await WithMediaAsync(async (phone, server) =>
        {
            var receive = MiExpressTransfer.ReceiveAsync(server, Loopback, Loopback, _ =>
            {
                confirmations++;
                return Task.FromResult<string?>(Destination);
            }, _ => { }, Token);
            var handshake = XiaomiMiExpress.Decode(await phone.ReceiveAsync(Token));
            await using var lanes = await XiaomiExpressLanes.ConnectAsync(Loopback, Loopback,
                (ushort)handshake.Value, (int)handshake.Length, handshake.Data, Token);
            await phone.SendAsync(XiaomiMiExpress.Bytes(1, offer), Token);
            var accepted = FileSendRequestResponseBody.Parser.ParseFrom(await ReadEnvelopeAsync(phone, 2));
            Assert.AreEqual(1, accepted.RequestId);
            Assert.AreEqual(0UL, accepted.RejectReason);
            await send(phone, lanes, offer);
            if (expectFailure)
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => receive);
            else
                Assert.AreEqual(2, (await receive).Count);
        });
        Assert.AreEqual(1, confirmations);
    }

    private async Task<ByteString> ReadEnvelopeAsync(IXiaomiMediaChannel peer, int expectedTag)
    {
        var message = XiaomiMiExpress.Decode(await peer.ReceiveAsync(Token));
        Assert.AreEqual(XiaomiExpressEventKind.Bytes, message.Kind);
        var envelope = FileSendEnvelope.Parser.ParseFrom(message.Data);
        Assert.AreEqual(expectedTag, envelope.Tag);
        return envelope.Body;
    }

    private async Task WithMediaAsync(Func<IXiaomiMediaChannel, IXiaomiMediaChannel, Task> exercise)
    {
        const uint sdkId = 0x125678;
        var key = RandomNumberGenerator.GetBytes(32);
        await using var server = XiaomiMediaServer.Bind(Loopback, Loopback, sdkId, key);
        var accept = server.AcceptAssociationAsync(Token);
        await using var client = await XiaomiMediaClient.ConnectAsync(
            Loopback, Loopback, (ushort)server.Port, sdkId, key, Token);
        await accept;
        await exercise(client, server);
    }

    private async Task<IReadOnlyList<XiaomiOutgoingFile>> PrepareAsync(params (string Name, int Size)[] files)
    {
        var paths = new List<string>();
        foreach (var file in files)
        {
            var path = Path.Combine(_directory.FullName, file.Name);
            await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(file.Size), Token);
            paths.Add(path);
        }
        return await XiaomiOutgoingFile.PrepareAsync(paths, _ => { }, Token);
    }

    private sealed class CompletedChannel : IXiaomiMediaChannel
    {
        private bool _closed;

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (_closed) throw new IOException("对端已关闭通道。");
            _closed = true;
            return Task.FromResult(XiaomiMiExpress.Bytes(1, XiaomiLyraProtocol.EncodeCompleteResponse(42)));
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true) =>
            throw new InvalidOperationException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class WrongReceiptChannel(IXiaomiMediaChannel inner) : IXiaomiMediaChannel
    {
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true)
        {
            var message = XiaomiMiExpress.Decode(data.Span);
            if (message.Kind == XiaomiExpressEventKind.Bytes &&
                FileSendEnvelope.Parser.ParseFrom(message.Data).Tag == XiaomiLyraProtocol.CompleteResponseTag)
                data = XiaomiMiExpress.Bytes(message.Serial, XiaomiLyraProtocol.EncodeCompleteResponse(-1));
            return inner.SendAsync(data, cancellationToken, waitForAck);
        }

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken) =>
            inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
