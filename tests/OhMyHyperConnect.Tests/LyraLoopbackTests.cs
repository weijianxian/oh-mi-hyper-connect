using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class LyraLoopbackTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("omhc-lyra-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));

    public void Dispose()
    {
        _deadline.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AccountRegistrationThroughTransportAndVerifiedSave(bool dropInitialPortRequest)
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var sender = await account.OpenAsync(receive: false, token);
        using var receiver = await account.OpenAsync(receive: true, token);
        var transport = new XiaomiTransferTransport(account);
        var source = Path.Combine(_directory.FullName, "演示文件.bin");
        var destination = Path.Combine(_directory.FullName, "接收");
        var data = RandomNumberGenerator.GetBytes(512 * 1024 + 37);
        await File.WriteAllBytesAsync(source, data, token);

        // Each desktop initiates its own Lyra networking connection to the peer.
        // After networking sync, forward the share service frames unchanged. Both
        // production clients perform a second authentication and open media directly.
        using var fromSender = Bind();
        using var fromReceiver = Bind();
        var connected = false;
        var receive = transport.ReceiveAsync(Device(fromReceiver), destination,
            verified =>
            {
                Assert.AreEqual($"{fromReceiver.LocalEndPoint}/{sender.FullId}", verified.Id);
                connected = true;
            },
            files =>
            {
                Assert.IsTrue(connected);
                Assert.IsFalse(Directory.Exists(destination));
                Assert.AreEqual(new TransferFile(Path.GetFileName(source), data.Length), files.Single());
                return Task.FromResult(true);
            }, _ => { }, token);
        var target = new TransferDevice($"{fromSender.LocalEndPoint}/{receiver.FullId}", "测试设备");
        var send = transport.SendAsync(target, [source], _ => { }, token);
        var transfer = Task.WhenAll(send, receive);
        var bridge = BridgeAsync(fromSender, fromReceiver, sender, receiver, token, dropInitialPortRequest);
        try
        {
            var first = await Task.WhenAny(transfer, bridge);
            await first;
            await transfer;
        }
        finally
        {
            await _deadline.CancelAsync();
            try { await bridge; }
            catch (OperationCanceledException) when (transfer.IsCompleted) { }
        }

        var saved = (await receive).Single();
        Assert.AreEqual(Path.Combine(destination, Path.GetFileName(source)), saved);
        CollectionAssert.AreEqual(data, await File.ReadAllBytesAsync(saved));
        using var peer = XiaomiLyraAuth.TryLoadCachedCertificate(sender, receiver.DeviceType, receiver.ShortId);
        Assert.IsNotNull(peer);
        CollectionAssert.AreEqual(receiver.Cert3.RawData, peer.RawData);
    }

    [TestMethod]
    public async Task FileSendAcceptsOnlyThePendingHyperOsPortResponseAfterAuthentication()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: true);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token);
        await using var client = await connecting;

        var source = Path.Combine(_directory.FullName, "文件.txt");
        await File.WriteAllTextAsync(source, "手机端口协商", token);
        var files = await XiaomiOutgoingFile.PrepareAsync([source], _ => { }, token);
        var send = client.SendFilesAsync(files, _ => { }, token);
        using var auth = XiaomiLyraAuth.CreateServer(phone, pc.DeviceType, pc.ShortId);
        var share = await AcceptServiceAsync(link, phone, auth, 129, XiaomiLyraProtocol.ShareTransferService, token);
        var (kind, frame) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
        Assert.AreEqual((byte)5, kind);
        Assert.AreEqual((byte)129, frame[0]);
        Assert.AreEqual((byte)1, frame[1]);
        var request = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(frame.AsSpan(2))).Body!;
        Assert.AreEqual(share.Full, request.Full);

        const uint sdkId = 4242;
        await using var media = XiaomiMediaServer.Bind(IPAddress.Loopback, IPAddress.Loopback,
            sdkId, request.Key.ToByteArray());
        Task ReplyAsync(ulong requestId, uint id, uint port)
        {
            var response = new PeerPortResponse { RequestId = requestId, SdkId = id, Port = port, Version = 1 };
            var control = XiaomiLyraClient.BuildChannelControl(3, response.ToByteArray());
            return link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(share.Local, false, control), token);
        }

        // 错误回包不能抢占本次请求。仅正确匹配的端口能完成关联和实际文件传输。
        await ReplyAsync(request.Id + 1, sdkId + 1, (uint)media.Port);
        await ReplyAsync(request.Id, 0, (uint)media.Port);
        await ReplyAsync(request.Id, sdkId, 65536);
        await ReplyAsync(request.Id, sdkId, (uint)media.Port);
        await media.AcceptAssociationAsync(token);
        var receive = MiExpressTransfer.ReceiveAsync(media, IPAddress.Loopback, IPAddress.Loopback,
            Path.Combine(_directory.FullName, "接收"), _ => Task.FromResult(true), _ => { }, token);
        await Task.WhenAll(send, receive);
        Assert.AreEqual("手机端口协商", await File.ReadAllTextAsync((await receive).Single(), token));
    }

    [TestMethod]
    public async Task IndependentChannelsShareOneAuthenticatedConnection()
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var sender = await account.OpenAsync(false, token);
        using var receiver = await account.OpenAsync(true, token);
        using var fromSender = Bind();
        using var fromReceiver = Bind();
        var transport = new XiaomiTransferTransport(account);
        var target = new TransferDevice($"{fromSender.LocalEndPoint}/{receiver.FullId}", "手机");
        var destination = Path.Combine(_directory.FullName, "接收");
        var first = Path.Combine(_directory.FullName, "A.txt");
        var second = Path.Combine(_directory.FullName, "B.txt");
        await File.WriteAllTextAsync(first, "第一个通道", token);
        await File.WriteAllTextAsync(second, "第二个通道", token);

        // 桥只接受一次主连接。第一条通道等待确认时，第二条通道须能独立认证、传输、关闭。
        var bridge = BridgeAsync(fromSender, fromReceiver, sender, receiver, token);
        var sendFirst = transport.SendAsync(target, [first], _ => { }, token);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accept = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var peer = await XiaomiLyraClient.ConnectAsync(receiver,
                (IPEndPoint)fromReceiver.LocalEndPoint!, "手机", token, publishReceive: true);
            var receiveFirst = peer.ReceiveFilesAsync(destination, _ =>
            {
                pending.SetResult();
                return accept.Task.WaitAsync(token);
            }, _ => { }, token);
            await pending.Task.WaitAsync(token);
            var receiveSecond = peer.ReceiveFilesAsync(destination, _ => Task.FromResult(true), _ => { }, token);
            var sendSecond = transport.SendAsync(target, [second], _ => { }, token);
            await Task.WhenAll(sendSecond, receiveSecond);
            Assert.IsFalse(sendFirst.IsCompleted);
            Assert.AreEqual("第二个通道", await File.ReadAllTextAsync((await receiveSecond).Single(), token));
            accept.SetResult(true);
            await Task.WhenAll(sendFirst, receiveFirst);
            Assert.AreEqual("第一个通道", await File.ReadAllTextAsync((await receiveFirst).Single(), token));
        }
        finally
        {
            await _deadline.CancelAsync();
            try { await bridge; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    [TestMethod]
    public async Task ClipboardUsesOnlyNewCopiesOnTheAuthenticatedDeviceAndStopsWhenDisabled()
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var pc = await account.OpenAsync(false, token);
        using var phone = await account.OpenAsync(true, token);
        using var endpoint = Bind();
        var target = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "手机");
        var clipboard = new FakeClipboard();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new DeviceSession(target, new XiaomiTransferTransport(account), clipboard);
        var sync = session.StartClipboardAsync(() => ready.SetResult());
        Assert.AreSame(sync, session.StartClipboardAsync(() => Assert.Fail()));
        clipboard.Copy("启用前的内容");
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (auth, slot) =>
        {
            await ready.Task.WaitAsync(token);
            clipboard.Copy("电脑的新内容");
            var (kind, packet) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
            Assert.AreEqual((byte)4, kind);
            var payload = auth.Decrypt(packet.AsSpan(1));
            Assert.AreEqual((byte)1, payload[0]);
            Assert.AreEqual("电脑的新内容", XiaomiClipboardProtocol.DecodeTopics(payload[1..]).Single().InlineText);
            var topic = XiaomiClipboardProtocol.EncodeTopic(17, ByteString.CopyFromUtf8("手机的新内容"));
            await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(slot, true, auth.Encrypt([1, .. topic])), token);
            Assert.AreEqual("手机的新内容", await clipboard.Changes.Reader.ReadAsync(token));

            var removed = XiaomiLyraProtocol.EncodeNetworkingSync(1, new NetworkDevice());
            await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(slot, true, auth.Encrypt([0, .. removed])), token);
            StringAssert.Contains(await sync.WaitAsync(token), "互联互通");
            Assert.IsFalse(clipboard.Listening);
        });
    }

    private sealed class FakeClipboard : ITextClipboard
    {
        public event Action<string>? TextCopied;
        public bool Listening => TextCopied != null;
        public Channel<string> Changes { get; } = Channel.CreateUnbounded<string>();
        public void Copy(string text) => TextCopied?.Invoke(text);
        public Task SetTextAsync(string text, CancellationToken token) => Changes.Writer.WriteAsync(text, token).AsTask();
    }

    private static Socket Bind()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static TransferDevice Device(Socket socket) => new(socket.LocalEndPoint!.ToString()!, "测试设备");

    private static async Task BridgeAsync(Socket fromSender, Socket fromReceiver,
        XiaomiLyraAccount sender, XiaomiLyraAccount receiver, CancellationToken token,
        bool dropInitialPortRequest = false)
    {
        await using var left = await XiaomiKcpServerLink.StartAsync(fromSender, IPAddress.Loopback, token);
        await using var right = await XiaomiKcpServerLink.StartAsync(fromReceiver, IPAddress.Loopback, token);
        await Task.WhenAll(
            NegotiateAsync(left, sender, receiver, published: false, token),
            NegotiateAsync(right, receiver, sender, published: true, token));

        async Task ForwardAsync(XiaomiKcpServerLink source, XiaomiKcpServerLink target, bool skipPortRequest)
        {
            try
            {
                while (true)
                {
                    var packet = await source.ReceiveAsync(token);
                    if (skipPortRequest && packet[0] >> 3 == 5)
                    {
                        // 模拟手机已经确认服务、尚未准备好处理端口请求。
                        skipPortRequest = false;
                        continue;
                    }
                    await target.SendAsync(packet, token);
                }
            }
            catch (IOException)
            {
                // A client closes its UDP endpoint as soon as its transfer returns.
                // The test waits for both public transport calls and checks their result.
            }
        }
        await Task.WhenAll(ForwardAsync(left, right, dropInitialPortRequest), ForwardAsync(right, left, false));
    }

    private static async Task NegotiateAsync(XiaomiKcpServerLink link, XiaomiLyraAccount client,
        XiaomiLyraAccount peer, bool published, CancellationToken token,
        Func<XiaomiLyraAuth, byte, Task>? clipboard = null)
    {
        const byte slot = 128;
        var request = XiaomiLyraProtocol.DecodePhysical(await link.ReceiveAsync(token)).SyncRequest!;
        Assert.AreEqual(client.ShortId, request.Device.ShortId.ToStringUtf8());
        var physical = new PhysicalFrameInner
        {
            Kind = 2,
            SyncReply = new PhysicalSyncReply
            {
                Medium = XiaomiLyraProtocol.MediumLan,
                Device = new PhysicalDevice
                {
                    ShortId = ByteString.CopyFromUtf8(peer.ShortId),
                    DeviceType = (ulong)peer.DeviceType,
                },
            },
        };
        await link.SendAsync(XiaomiLyraProtocol.Mesh(1, new PhysicalOuter
        {
            Envelope = new PhysicalEnvelope { Frame = physical },
        }.ToByteArray()), token);

        using var auth = XiaomiLyraAuth.CreateServer(peer, client.DeviceType, client.ShortId);
        var sync = await AcceptServiceAsync(link, peer, auth, slot, XiaomiLyraProtocol.NetworkingService, token);

        var (kind, body) = XiaomiLyraProtocol.Unmesh(await link.ReceiveAsync(token));
        Assert.AreEqual((byte)4, kind);
        var device = NetworkingEnvelope.Parser.ParseFrom(auth.Decrypt(body.AsSpan(1)).AsSpan(1)).Sync.Device;
        Assert.AreEqual(published, device.Services.Any(item => item.Name == "miLyraShare"));
        Assert.AreEqual(client.FullId, device.FullId.ToStringUtf8());
        var capabilities = new NetworkDevice
        {
            ShortId = peer.ShortId,
            DeviceType = (ulong)peer.DeviceType
        };
        if (clipboard != null)
        {
            Assert.IsTrue(device.Services.Any(item => item.App == "pcmanager" && item.Name == "universalClipboard"));
            capabilities.Services.Add(new DeviceService { App = "com.milink.service", Name = "universalClipboard" });
        }
        var networking = XiaomiLyraProtocol.EncodeNetworkingReply(0, 1, capabilities);
        await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(
            sync.Local, true, auth.Encrypt([0, .. networking])), token);
        if (clipboard != null) await clipboard(auth, sync.Local);
    }

    private static async Task<byte[]> ReceiveServiceAsync(XiaomiKcpServerLink link, CancellationToken token)
    {
        while (true)
        {
            var packet = await link.ReceiveAsync(token);
            if (packet[0] >> 3 == 1 && XiaomiLyraProtocol.DecodePhysical(packet) is { Kind: 4, Heartbeat: not null })
                continue;
            return packet;
        }
    }

    private static async Task<LogicalDecoded> AcceptServiceAsync(XiaomiKcpServerLink link, XiaomiLyraAccount peer,
        XiaomiLyraAuth auth, byte slot, string name, CancellationToken token)
    {
        var sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var request = LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync;
        Assert.AreEqual(name, request.Service);
        Assert.AreEqual(name == XiaomiLyraProtocol.ShareTransferService ? 48UL : 16UL, request.Trust);
        await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSyncReply(
            slot, sync.Local, sync.Full, name, peer.Uid), token);
        while (!auth.Complete)
        {
            var frame = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            var data = LogicalInner.Parser.ParseFrom(frame.Body.Span).Auth.Payload;
            var reply = auth.HandleServer(data.Span)!;
            await link.SendAsync(XiaomiLyraProtocol.EncodeAuthExchange(slot, sync.Local, sync.Full, reply), token);
        }
        var service = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var clear = LogicalInner.Parser.ParseFrom(auth.Decrypt(service.Body.Span));
        Assert.AreEqual(name, clear.ServiceRequest.Service);
        var accepted = new LogicalInner { Kind = 2, ServiceResponse = new ServiceResponse { Status = 0 } };
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            slot, sync.Local, sync.Full, true, auth.Encrypt(accepted.ToByteArray())), token);
        var ack = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(3UL, LogicalInner.Parser.ParseFrom(auth.Decrypt(ack.Body.Span)).Kind);
        return sync;
    }
}
