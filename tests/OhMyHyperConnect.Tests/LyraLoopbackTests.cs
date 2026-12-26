using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed partial class LyraLoopbackTests : IDisposable
{
    private const byte NetworkingSlot = 128;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("omhc-lyra-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));

    public void Dispose()
    {
        _deadline.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestMethod]
    public async Task RegionUpdatePreservesServicesAndDoesNotReadvertiseCamera()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: true);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await using var client = await connecting;
            Assert.AreEqual("cn", initial.Region);
            var peer = new NotificationPeer(link, network, slot, pc, phone, initial, token);
            var device = new NetworkDevice { ShortId = phone.ShortId, Region = "us" };
            await peer.SendAsync(0, XiaomiLyraProtocol.EncodeNetworkingReply(0, 2, device));
            var updated = await peer.ExpectServicesAsync(enabled: false);
            Assert.AreEqual("us", updated.Region);
            Assert.AreEqual("us", client.PeerRegion);

            // 再次看到同一区域只应答本次同步，不能再额外发一份服务表。
            await peer.SendAsync(0, XiaomiLyraProtocol.EncodeNetworkingSync(3, device));
            var reply = NetworkingEnvelope.Parser.ParseFrom(await peer.ReceiveAsync(0));
            Assert.AreEqual(2UL, reply.Kind);
            Assert.AreEqual(3UL, reply.Reply.Version);
            Assert.AreEqual(updated, reply.Reply.Device);
        });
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
        var receive = transport.ReceiveAsync(Device(fromReceiver),
            verified =>
            {
                Assert.AreEqual($"{fromReceiver.LocalEndPoint}/{sender.FullId}", verified.Id);
                Assert.AreEqual(sender.FullId, verified.StableId);
                connected = true;
            },
            files =>
            {
                Assert.IsTrue(connected);
                Assert.IsFalse(Directory.Exists(destination));
                Assert.AreEqual(new TransferFile(Path.GetFileName(source), data.Length), files.Single());
                return Task.FromResult<string?>(destination);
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
            _ => Task.FromResult<string?>(Path.Combine(_directory.FullName, "接收")), _ => { }, token);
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
        var otherDestination = Path.Combine(_directory.FullName, "另一接收位置");
        var first = Path.Combine(_directory.FullName, "A.txt");
        var second = Path.Combine(_directory.FullName, "B.txt");
        await File.WriteAllTextAsync(first, "第一个通道", token);
        await File.WriteAllTextAsync(second, "第二个通道", token);

        // 桥只接受一次主连接。第一条通道等待确认时，第二条通道须能独立认证、传输、关闭。
        var bridge = BridgeAsync(fromSender, fromReceiver, sender, receiver, token);
        var sendFirst = transport.SendAsync(target, [first], _ => { }, token);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accept = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var peer = await XiaomiLyraClient.ConnectAsync(receiver,
                (IPEndPoint)fromReceiver.LocalEndPoint!, "手机", token, publishReceive: true);
            var receiveFirst = peer.ReceiveFilesAsync(_ =>
            {
                pending.SetResult();
                return accept.Task.WaitAsync(token);
            }, _ => { }, token);
            await pending.Task.WaitAsync(token);
            var receiveSecond = peer.ReceiveFilesAsync(_ => Task.FromResult<string?>(otherDestination), _ => { }, token);
            var sendSecond = transport.SendAsync(target, [second], _ => { }, token);
            await Task.WhenAll(sendSecond, receiveSecond);
            Assert.IsFalse(sendFirst.IsCompleted);
            Assert.IsFalse(Directory.Exists(destination));
            Assert.AreEqual(Path.Combine(otherDestination, "B.txt"), (await receiveSecond).Single());
            Assert.AreEqual("第二个通道", await File.ReadAllTextAsync((await receiveSecond).Single(), token));
            accept.SetResult(destination);
            await Task.WhenAll(sendFirst, receiveFirst);
            Assert.AreEqual(Path.Combine(destination, "A.txt"), (await receiveFirst).Single());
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
        await NegotiateAsync(link, pc, phone, false, token, async (auth, slot, _) =>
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

    [TestMethod]
    [DataRow(false, false, 5)]
    [DataRow(false, true, 5)]
    [DataRow(true, false, 5)]
    [DataRow(true, true, 5)]
    [DataRow(false, false, 55)]
    public async Task ScreenReceivesVideoAndClosesWithoutInterruptingClipboard(
        bool ackOnly, bool plaintextPort, int portMessage)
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
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await ready.Task.WaitAsync(token);
            var frames = Channel.CreateUnbounded<H264Frame>();
            var demuxer = new MpegTsDemuxer(frame => frames.Writer.TryWrite(frame));
            var screen = session.StartScreenAsync(data => demuxer.Push(data.Span));
            Assert.AreSame(screen, session.StartScreenAsync(_ => Assert.Fail()));

            // 投屏在现有连接上打开第二条经过认证的逻辑通道。
            using var auth = XiaomiLyraAuth.CreateServer(phone, pc.DeviceType, pc.ShortId);
            var cast = await AcceptServiceAsync(link, phone, auth, 129, "com.xiaomi.mirror:cast", token, ackOnly);
            var (kind, control) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
            Assert.AreEqual((byte)5, kind);
            Assert.AreEqual((byte)129, control[0]);
            Assert.AreEqual((byte)1, control[1]);
            var request = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(control.AsSpan(2))).Body!;
            Assert.AreEqual(cast.Full, request.Full);
            const uint sdk = 4242;
            await using var media = XiaomiMediaServer.Bind(IPAddress.Loopback, IPAddress.Loopback,
                sdk, request.Key.ToByteArray());
            var response = new PeerPortResponse
            {
                RequestId = request.Id, SdkId = sdk, Port = (uint)media.Port, Version = 1
            };
            if (plaintextPort)
            {
                // 错误请求 ID 和损坏的长度不能抢占后续正确应答。用不同 SDK ID 使误关联可观测。
                var stale = response.Clone();
                stale.SdkId++;
                stale.RequestId++;
                var wrongId = XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray());
                await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(cast.Local, false, wrongId), token);
                stale.RequestId = request.Id;
                var truncated = XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray());
                truncated[5]++;
                await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(cast.Local, false, truncated), token);
            }
            var reply = XiaomiLyraClient.BuildChannelControl(3, response.ToByteArray());
            await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(cast.Local, !plaintextPort,
                plaintextPort ? reply : auth.Encrypt(reply)), token);
            await media.AcceptAssociationAsync(token);
            Assert.AreEqual("0C020000001804", Convert.ToHexString(await media.ReceiveAsync(token)));

            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var rtspPort = (uint)((IPEndPoint)server.LocalEndpoint).Port;
            IMessage configuration = portMessage == 55
                ? new UpdateMirrorPort { SessionId = 42, Port = rtspPort }
                : new ScreenUpdate { SessionId = 42, Port = rtspPort };
            var update = new byte[configuration.CalculateSize() + 5];
            update[0] = (byte)portMessage;
            BinaryPrimitives.WriteInt32LittleEndian(update.AsSpan(1), update.Length - 5);
            configuration.WriteTo(update.AsSpan(5));
            await media.SendAsync(update, token);
            using var source = await server.AcceptTcpClientAsync(token);
            using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var stream = source.GetStream();
            var wire = new WfdRtsp(stream);
            var port = await WfdLoopbackTests.NegotiateAsync(stream, wire,
                ((IPEndPoint)rtp.Client.LocalEndPoint!).Port, ((IPEndPoint)rtcp.Client.LocalEndPoint!).Port, token);
            var receiver = new IPEndPoint(IPAddress.Loopback, port);
            var packet = WfdProtocolTests.Packet(1);
            MpegTsDemuxerTests.SampleKeyFramePacket().CopyTo(packet, 12);
            await rtp.SendAsync(packet, receiver, token);
            var first = await frames.Reader.ReadAsync(token);
            Assert.IsTrue(first.IsKeyFrame);
            Assert.AreEqual((1280, 720), (first.Width, first.Height));
            Assert.AreEqual(TimeSpan.Zero, first.Timestamp);

            async Task<byte[]> NextControlAsync()
            {
                byte[] data;
                do { data = await media.ReceiveAsync(token); } while (data is [0, 0, 0, 0, 0]);
                return data;
            }
            Assert.IsTrue(session.TrySendScreenInput(new ScreenInput.Key(ScreenKey.RecentApps)));
            Assert.AreEqual("040B000000082A1A0508BB0118012801", Convert.ToHexString(await NextControlAsync()));
            Assert.AreEqual("0409000000082A1A0308BB012801", Convert.ToHexString(await NextControlAsync()));

            // 首帧和反控之后再应答 PLAY 触发的 IDR 请求。连续发送 P 帧，覆盖 TS 计数器回绕。
            await wire.WriteAsync("RTSP/1.0 200 OK", 4, "Session: screen-1", "", token);
            const int predictedCount = 16;
            for (var i = 1; i <= predictedCount; i++)
                await rtp.SendAsync(PredictedScreenPacket(i), receiver, token);
            for (var i = 1; i <= predictedCount; i++)
            {
                var frame = await frames.Reader.ReadAsync(token);
                Assert.IsFalse(frame.IsKeyFrame);
                Assert.IsFalse(frame.Discontinuous);
                Assert.AreEqual((1280, 720), (frame.Width, frame.Height));
                CollectionAssert.AreEqual(new byte[] { 0, 0, 1, 0x41, 0x9a, 0x20, (byte)i }, frame.Data);
                // 原首帧样本没有 PTS，第一段沿用 30 fps，随后须按 90 kHz 时钟的 1800 刻度推进。
                var expected = TimeSpan.FromSeconds(1.0 / 30) + TimeSpan.FromMilliseconds((i - 1) * 20);
                Assert.AreEqual(expected, frame.Timestamp);
            }
            session.StopScreen();
            var close = await NextControlAsync();
            Assert.AreEqual("0C02000000082A", Convert.ToHexString(close));
            await media.SendAsync(Convert.FromHexString("05020000001803"), token);
            var teardown = await wire.ReadAsync(token);
            Assert.IsNotNull(teardown);
            StringAssert.StartsWith(teardown.StartLine, "TEARDOWN ");
            await wire.WriteAsync("RTSP/1.0 200 OK", teardown.CSeq, "Session: screen-1", "", token);
            Assert.IsNull(await screen.WaitAsync(token));
            Assert.IsFalse(frames.Reader.TryPeek(out _));
            var closed = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(cast.Full, closed.Full);
            Assert.AreEqual((byte)129, closed.Remote);
            Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);

            var text = XiaomiClipboardProtocol.EncodeTopic(8, ByteString.CopyFromUtf8("投屏结束后"));
            await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(slot, true, network.Encrypt([1, .. text])), token);
            Assert.AreEqual("投屏结束后", await clipboard.Changes.Reader.ReadAsync(token));
            session.StopClipboard();
            Assert.IsNull(await sync.WaitAsync(token));
            Assert.IsFalse(clipboard.Listening);
        });
    }

    private static byte[] PredictedScreenPacket(int index)
    {
        // 与首帧共用 SSRC 和视频 PID 0x1011。样本的 PTS 均小于 2^15，末字节标记帧序。
        var pts = 3000 + (index - 1) * 1800;
        var packet = WfdProtocolTests.Packet((ushort)(index + 1));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)pts);
        ReadOnlySpan<byte> pes = [
            0, 0, 1, 0xe0, 0, 15, 0x84, 0x80, 5, 0x21, 0, 1, (byte)(pts >> 7), (byte)((pts << 1) | 1),
            0, 0, 1, 0x41, 0x9a, 0x20, (byte)index
        ];
        var ts = packet.AsSpan(12);
        ts[1] = 0x50;
        ts[2] = 0x11;
        ts[3] = (byte)(0x30 | (index & 15));
        ts[4] = (byte)(ts.Length - 5 - pes.Length);
        ts[6..^pes.Length].Fill(0xff);
        pes.CopyTo(ts[^pes.Length..]);
        return packet;
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(false, false, false)]
    [DataRow(false, false, true)]
    public async Task PhonePreparedCastWaitsForUserAndIsClaimedOnlyOnce(
        bool quickPort, bool waitForHeartbeat, bool staleControl)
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

        const uint full = 0x123456;
        await using var media = await PreparePhoneCastAsync(link, pc, phone, full, token, quickPort, staleControl);
        // 一种情况等候手机保活，另一种在 ServerInfo 返回后立即点击，覆盖 400 ms 就绪期。
        if (waitForHeartbeat)
            Assert.AreEqual("0000000000", Convert.ToHexString(await media.ReceiveAsync(token)));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var open = media.ReceiveAsync(token);
        var screen = client.MirrorScreenAsync(_ => Assert.Fail(), stop.Token);
        var next = ReceiveServiceAsync(link, token);
        Assert.AreSame(open, await Task.WhenAny(open, next, screen));
        Assert.AreEqual("0C020000001804", Convert.ToHexString(await open));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.MirrorScreenAsync(_ => Assert.Fail(), token));
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => screen.WaitAsync(token));
        var closed = XiaomiLyraProtocol.DecodeLogical(await next);
        Assert.AreEqual(full, closed.Full);
        Assert.AreEqual((byte)3, closed.Remote);
        Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);
    }

    [TestMethod]
    public async Task IncompletePhoneCastYieldsToActiveOpenAndFailureAllowsRetry()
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

        // 手机只发 Sync，停在认证前。主动打开和入站清理允许任意先后顺序。
        const uint full = 0x123456;
        await SendCastSyncAsync(link, phone, full, token);
        var pending = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, pending.Full);
        var screen = client.MirrorScreenAsync(_ => Assert.Fail(), token);
        var first = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var second = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var (closed, active) = first.Full == full ? (first, second) : (second, first);
        Assert.AreEqual(full, closed.Full);
        Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);
        Assert.AreEqual(XiaomiLyraProtocol.CastService, LogicalInner.Parser.ParseFrom(active.Body.Span).Sync.Service);
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(129, active.Local, active.Full, false,
            new LogicalInner { Kind = 4, Close = new LogicalClose() }), token);
        await Assert.ThrowsAsync<ScreenConnectionException>(() => screen.WaitAsync(token));
        var failed = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(active.Full, failed.Full);
        Assert.IsNotNull(LogicalInner.Parser.ParseFrom(failed.Body.Span).Close);

        // 主动建连被拒后，原主连接仍然可以再次接收手机提供的 CAST。
        await using var retry = await PreparePhoneCastAsync(link, pc, phone, full + 1, token);
    }

    [TestMethod]
    public async Task FileReceiverDoesNotAcceptPhoneCast()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var receiver = issuer.CreateAccount(_directory.FullName, receive: true);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: false);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(receiver, (IPEndPoint)endpoint.LocalEndPoint!,
            "接收端", token, publishReceive: true);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, receiver, phone, true, token);
        await using var client = await connecting;
        await SendCastSyncAsync(link, phone, 0x123456, token);
        using var silent = CancellationTokenSource.CreateLinkedTokenSource(token);
        silent.CancelAfter(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<OperationCanceledException>(() => ReceiveServiceAsync(link, silent.Token));
        token.ThrowIfCancellationRequested();
        Assert.IsFalse(client.Disconnected.IsCancellationRequested);
    }

    private static Task SendCastSyncAsync(XiaomiKcpServerLink link, XiaomiLyraAccount phone,
        uint full, CancellationToken token) =>
        link.SendAsync(XiaomiLyraProtocol.EncodeServiceSync(3, full, XiaomiLyraProtocol.CastService,
            XiaomiLyraProtocol.PairTrust, 10_000, phone.Uid), token);

    private static async Task<XiaomiMediaClient> PreparePhoneCastAsync(XiaomiKcpServerLink link,
        XiaomiLyraAccount pc, XiaomiLyraAccount phone, uint full, CancellationToken token,
        bool quickPort = true, bool staleControl = false)
    {
        await SendCastSyncAsync(link, phone, full, token);
        var sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, sync.Full);
        Assert.AreEqual(XiaomiLyraProtocol.CastService, LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync.Service);
        if (staleControl)
        {
            // 手机以槽位 3 建链。相同 full 下其他槽位的空认证帧和关闭帧都不属于本次握手。
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(4, sync.Local, full, false, [0x08, 0x06]), token);
            var close = new LogicalInner { Kind = 4, Close = new LogicalClose() };
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(4, sync.Local, full, false, close), token);
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(sync.Remote, 127, full, false, close), token);
        }
        using var auth = new XiaomiLyraAuth(phone, pc.DeviceType, pc.ShortId);
        var payload = auth.ClientNotify();
        while (!auth.Complete)
        {
            await link.SendAsync(XiaomiLyraProtocol.EncodeAuthExchange(sync.Remote, sync.Local, full, payload, 73), token);
            var response = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(full, response.Full);
            Assert.AreEqual(sync.Remote, response.Remote);
            var exchange = LogicalInner.Parser.ParseFrom(response.Body.Span).Auth;
            Assert.IsNotNull(exchange);
            Assert.AreEqual(73UL, exchange.Kind);
            payload = auth.Handle(exchange.Payload.Span)!;
        }
        Assert.AreEqual(pc.FullId, auth.PeerFullId);

        var key = RandomNumberGenerator.GetBytes(32);
        var port = new PeerPortRequest { Id = 42, Full = full, Version = 1, Key = ByteString.CopyFrom(key) };
        var request = new LogicalInner
        {
            Kind = 1,
            ServiceRequest = new ServiceRequest
            {
                Service = XiaomiLyraProtocol.CastService,
                Trust = XiaomiLyraProtocol.PairTrust,
                Version = 1,
                UserData = quickPort ? new UserInfo { QuickPeerPort = port.ToByteString() }.ToByteString() : ByteString.Empty
            }
        };
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            sync.Remote, sync.Local, full, true, auth.Encrypt(request.ToByteArray())), token);
        var accepted = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, accepted.Full);
        Assert.AreEqual(0UL, LogicalInner.Parser.ParseFrom(auth.Decrypt(accepted.Body.Span)).ServiceResponse.Status);
        if (!quickPort)
        {
            if (staleControl)
            {
                // 服务已获准，此时缺少目标槽位的明文 Close 不能抢在有效的端口请求前关掉通道。
                await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(sync.Remote, 0, full, false,
                    new LogicalInner { Kind = 4, Close = new LogicalClose { Reason = 52019 } }), token);
            }
            // 独立的加密 PeerPortRequest 早于服务 ACK，手机在收到端口应答后才确认。
            var early = XiaomiLyraClient.BuildChannelControl(2, port.ToByteArray());
            await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(sync.Local, true, auth.Encrypt(early)), token);
        }
        var (kind, control) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
        Assert.AreEqual((byte)5, kind);
        Assert.AreEqual(sync.Remote, control[0]);
        var reply = (PeerPortResponse)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(control.AsSpan(2))).Body!;
        Assert.AreEqual(port.Id, reply.RequestId);
        if (!quickPort)
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                sync.Remote, sync.Local, full, true, auth.Encrypt([0x08, 0x03])), token);
        return await XiaomiMediaClient.ConnectAsync(IPAddress.Loopback, IPAddress.Loopback,
            checked((ushort)reply.Port), reply.SdkId, key, token);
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
        Func<XiaomiLyraAuth, byte, NetworkDevice, Task>? clipboard = null, DeviceService? peerService = null)
    {
        var request = XiaomiLyraProtocol.DecodePhysical(await link.ReceiveAsync(token)).SyncRequest!;
        Assert.AreEqual(client.ShortId, request.Device.ShortId.ToStringUtf8());
        Assert.AreEqual((ulong)client.DeviceType, request.Device.DeviceType);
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
        var sync = await AcceptServiceAsync(link, peer, auth, NetworkingSlot, XiaomiLyraProtocol.NetworkingService, token);

        var (kind, body) = XiaomiLyraProtocol.Unmesh(await link.ReceiveAsync(token));
        Assert.AreEqual((byte)4, kind);
        Assert.AreEqual(NetworkingSlot, body[0]);
        var device = NetworkingEnvelope.Parser.ParseFrom(auth.Decrypt(body.AsSpan(1)).AsSpan(1)).Sync.Device;
        Assert.AreEqual(published, device.Services.Any(item => item.Name == "miLyraShare"));
        Assert.IsFalse(device.Services.Any(item => item.Name is "cameraP2P" or "distributedHardware" or "cameraCommand"));
        var cast = device.Services.SingleOrDefault(item => item.App == "com.xiaomi.mirror" && item.Name == "cast");
        if (published) Assert.AreEqual(1, device.Services.Count);
        else CollectionAssert.AreEqual(new byte[] { 1, 0, 0x40, 0x10 }, cast!.Data.ToByteArray());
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
        if (peerService != null) capabilities.Services.Add(peerService);
        var networking = XiaomiLyraProtocol.EncodeNetworkingReply(0, 1, capabilities);
        await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(
            sync.Local, true, auth.Encrypt([0, .. networking])), token);
        if (clipboard != null) await clipboard(auth, sync.Local, device);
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
        XiaomiLyraAuth auth, byte slot, string name, CancellationToken token, bool ackOnly = false, ulong status = 0,
        uint? expectedTrust = null, ulong? firstExchangeId = null)
    {
        var sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var request = LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync;
        Assert.AreEqual(name, request.Service);
        var highTrust = name is XiaomiLyraProtocol.ShareTransferService or XiaomiLyraProtocol.SharedChannelService;
        Assert.AreEqual(expectedTrust ?? (highTrust ? 48U : 16U), request.Trust);
        await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSyncReply(
            slot, sync.Local, sync.Full, name, peer.Uid, expectedTrust ?? XiaomiLyraProtocol.PairTrust), token);
        // Networking 和后续 CAST / 文件通道占用不同的交换编号。手机回复时指定自己的编号。
        var exchangeId = firstExchangeId ?? (name == XiaomiLyraProtocol.NetworkingService ? 1UL : 2UL);
        while (!auth.Complete)
        {
            var frame = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(sync.Full, frame.Full);
            Assert.AreEqual(slot, frame.Remote);
            var exchange = LogicalInner.Parser.ParseFrom(frame.Body.Span).Auth;
            Assert.AreEqual(exchangeId, exchange.Kind);
            var reply = auth.HandleServer(exchange.Payload.Span)!;
            exchangeId = 42;
            await link.SendAsync(XiaomiLyraProtocol.EncodeAuthExchange(slot, sync.Local, sync.Full, reply, exchangeId), token);
        }
        var service = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(sync.Full, service.Full);
        Assert.IsTrue(service.Encrypted);
        Assert.AreEqual(slot, service.Remote);
        var clear = LogicalInner.Parser.ParseFrom(auth.Decrypt(service.Body.Span));
        Assert.AreEqual(name, clear.ServiceRequest.Service);
        Assert.AreEqual(request.Trust, clear.ServiceRequest.Trust);
        if (ackOnly)
        {
            // Kind=3，成功时可省略整个可选的 Ack 字段。
            var response = new LogicalInner { Kind = 3 };
            if (status != 0) response.Ack = new LogicalAck { StatusCode = checked((uint)status) };
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                slot, sync.Local, sync.Full, true, auth.Encrypt(response.ToByteArray())), token);
            return sync;
        }
        var accepted = new LogicalInner { Kind = 2, ServiceResponse = new ServiceResponse { Status = status } };
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            slot, sync.Local, sync.Full, true, auth.Encrypt(accepted.ToByteArray())), token);
        if (status != 0) return sync;
        var ack = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(slot, ack.Remote);
        Assert.AreEqual(3UL, LogicalInner.Parser.ParseFrom(auth.Decrypt(ack.Body.Span)).Kind);
        return sync;
    }
}
