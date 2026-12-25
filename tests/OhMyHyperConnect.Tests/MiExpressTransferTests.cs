using System.Net;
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
