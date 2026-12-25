using System.Net;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    [TestMethod]
    [DataRow("standalone", 0)]
    [DataRow("reply", 0)]
    [DataRow("reply", 1)]
    [DataRow("reply", 2)]
    [DataRow("cancel", 0)]
    [DataRow("timeout", 0)]
    [DataRow("unsupported", 0)]
    [DataRow("mismatch", 2)]
    public async Task RecentAppsOpensOneRpcAndOnlyClosesItsOwnChannel(string outcome, int retries)
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var pc = await account.OpenAsync(false, token);
        // 离线签发者使用两份不同的 PC 测试身份，第二份模拟 RecentApps 服务端。
        using var peer = issuer.Authority.CreateAccount(_directory.FullName, receive: false, pc.Uid);
        using var endpoint = Bind();
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{peer.FullId}", "模拟手机")
        {
            StableId = peer.FullId
        };
        var transport = new XiaomiTransferTransport(account);
        IRecentAppsTransport recent = transport;
        var clipboard = new FakeClipboard();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new DeviceSession(device, transport, clipboard);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var standalone = outcome is "standalone" or "unsupported" or "mismatch";
        var syncing = standalone ? null : session.StartClipboardAsync(() => ready.SetResult());
        var firstQuery = standalone ? recent.GetRecentAppsAsync(device, cancel.Token) : null;
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, peer, false, token, async (network, slot, announced) =>
        {
            Assert.AreEqual((ulong)XiaomiLyraProtocol.PcDeviceType, announced.DeviceType);
            var service = announced.Services.Single(s => s.App == "com.xiaomi.mirror" && s.Name == "RecentApps");
            CollectionAssert.AreEqual(new byte[] { 1 }, service.Data.ToByteArray());
            if (syncing != null)
            {
                await ready.Task.WaitAsync(token);
                await Assert.ThrowsAsync<TransferDeviceUnavailableException>(() =>
                    recent.GetRecentAppsAsync(device with { StableId = pc.FullId }, token));
            }

            var query = firstQuery ?? recent.GetRecentAppsAsync(device, cancel.Token);
            uint[] trusts = [0x10, 0x30, 0x28];
            Task<LogicalDecoded> ReplyAsync(XiaomiLyraAuth server, int attempt, uint result) =>
                AcceptServiceAsync(link, peer, server, 129, "com.xiaomi.mirror:RecentApps", token,
                    ackOnly: attempt > 0, status: result, expectedTrust: trusts[attempt],
                    firstExchangeId: 2UL + (ulong)attempt);

            for (int attempt = 0; attempt < retries; attempt++)
            {
                using var rejected = XiaomiLyraAuth.CreateServer(peer, pc.DeviceType, pc.ShortId);
                var failed = await ReplyAsync(rejected, attempt, 52019);
                await ExpectRecentAppsCloseAsync(link, failed.Full, token);
            }

            using var auth = XiaomiLyraAuth.CreateServer(peer, pc.DeviceType, pc.ShortId);
            uint status = outcome switch { "unsupported" => 52017U, "mismatch" => 52019U, _ => 0U };
            var rpc = await ReplyAsync(auth, retries, status);
            if (status != 0)
            {
                await ExpectRecentAppsCloseAsync(link, rpc.Full, token);
                var error = await Assert.ThrowsExactlyAsync<XiaomiServiceRejectedException>(
                    () => query.WaitAsync(token));
                Assert.AreEqual("com.xiaomi.mirror:RecentApps", error.Service);
                Assert.AreEqual((ulong)status, error.Status);
                return;
            }

            var (kind, control) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
            Assert.AreEqual((byte)5, kind);
            Assert.AreEqual((byte)129, control[0]);
            Assert.AreEqual((byte)1, control[1]);
            var request = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(control.AsSpan(2))).Body!;
            Assert.AreEqual(rpc.Full, request.Full);
            const uint sdk = 4242;
            await using var media = XiaomiMediaServer.Bind(IPAddress.Loopback, IPAddress.Loopback,
                sdk, request.Key.ToByteArray());
            var port = new PeerPortResponse
            {
                RequestId = request.Id, SdkId = sdk, Port = (uint)media.Port, Version = 1
            };
            // 此服务只接收加密的端口应答。若误采纳明文应答，错误的 SDK ID 会使后续关联失败。
            var plain = port.Clone();
            plain.SdkId++;
            await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(rpc.Local, false,
                XiaomiLyraClient.BuildChannelControl(3, plain.ToByteArray())), token);
            var reply = XiaomiLyraClient.BuildChannelControl(3, port.ToByteArray());
            await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(rpc.Local, true, auth.Encrypt(reply)), token);
            await media.AcceptAssociationAsync(token);
            var requestFrame = await media.ReceiveAsync(token);
            Assert.AreEqual("48020000001001", Convert.ToHexString(requestFrame));

            // 单独构造的线格式样本含一个图标。帧头和正文都跨包，查询期间不打开桌面。
            var frame = Convert.FromHexString("48200000000A1C121012086F72672E64656D6F2204010203041A081206E6BC94E7A4BA1002");
            if (retries > 0)
            {
                // 同一个 SDK 包中既有回显的末字节，也有应答的部分帧头。
                await media.SendAsync(requestFrame.AsMemory(0, 6), token);
                await media.SendAsync(new byte[] { requestFrame[6], frame[0], frame[1], frame[2] }, token);
            }
            else await media.SendAsync(frame.AsMemory(0, 3), token);
            await media.SendAsync(frame.AsMemory(3, 12), token);
            switch (outcome)
            {
                case "standalone":
                case "reply":
                    await media.SendAsync(frame.AsMemory(15), token, waitForAck: false);
                    Assert.AreEqual(new RecentPhoneApp("org.demo", "演示"), (await query.WaitAsync(token)).Single());
                    break;
                case "cancel":
                    await cancel.CancelAsync();
                    await Assert.ThrowsAsync<OperationCanceledException>(() => query.WaitAsync(token));
                    break;
                case "timeout":
                    await Assert.ThrowsAsync<TimeoutException>(() => query.WaitAsync(token));
                    break;
            }
            await ExpectRecentAppsCloseAsync(link, rpc.Full, token);

            if (syncing == null) return;
            var text = XiaomiClipboardProtocol.EncodeTopic(1, ByteString.CopyFromUtf8("仍然可用"));
            await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(slot, true, network.Encrypt([1, .. text])), token);
            Assert.AreEqual("仍然可用", await clipboard.Changes.Reader.ReadAsync(token));
            session.StopClipboard();
            Assert.IsNull(await syncing.WaitAsync(token));
        });
    }

    [TestMethod]
    [DataRow("sync", 52019U)]
    [DataRow("auth", 52019U)]
    [DataRow("auth", 52020U)]
    [DataRow("auth", 0U)]
    [DataRow("port", 52019U)]
    [DataRow("port", 52017U)]
    public async Task RecentAppsOnlyRetriesAMatchingTrustRejectionDuringSetup(string stage, uint status)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var peer = issuer.CreateAccount(_directory.FullName, receive: false);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, peer, false, token);
        await using var client = await connecting;
        var target = new TransferDevice($"{endpoint.LocalEndPoint}/{peer.FullId}", "手机") { StableId = peer.FullId };
        var query = client.GetRecentAppsAsync(target, token);
        const string service = XiaomiLyraProtocol.RecentAppsService;
        LogicalInner Response(uint code) => stage == "port"
            ? new LogicalInner { Kind = 4, Close = new LogicalClose { Reason = code } }
            : new LogicalInner { Kind = 2, ServiceResponse = new ServiceResponse { Status = code } };

        LogicalDecoded sync;
        if (stage == "port")
        {
            using var server = XiaomiLyraAuth.CreateServer(peer, pc.DeviceType, pc.ShortId);
            sync = await AcceptServiceAsync(link, peer, server, 129, service, token);
            var (kind, payload) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
            Assert.AreEqual((byte)5, kind);
            Assert.AreEqual((byte)129, payload[0]);
            var port = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(server.Decrypt(payload.AsSpan(2))).Body!;
            Assert.AreEqual(sync.Full, port.Full);

            // 已认证通道收到同一 Full 的明文 Close(0)，缺任一槽位都应继续等待真正的拒绝。
            var close = Response(0);
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(0, 0, sync.Full, false, close), token);
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(0, sync.Local, sync.Full, false, close), token);
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(129, 0, sync.Full, false, close), token);
        }
        else
        {
            sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            var request = LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync;
            Assert.AreEqual(service, request.Service);
            Assert.AreEqual(0x10U, request.Trust);
            if (stage == "auth")
            {
                // 缺少 Sync 和发往其他槽位的同步都不能启动认证。旧版可省略目标槽位。
                await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    130, sync.Local, sync.Full, false, [0x08, 0x05]), token);
                await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSyncReply(
                    130, 127, sync.Full, service, peer.Uid), token);
                await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSyncReply(
                    129, 0, sync.Full, service, peer.Uid), token);
                var exchange = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
                Assert.AreEqual((byte)129, exchange.Remote);
                Assert.AreEqual(2UL, LogicalInner.Parser.ParseFrom(exchange.Body.Span).Auth.Kind);

                // 同一 Full 的空 Kind=6 曾把对端从 129 改成 130，导致随后错误升级信任等级。
                await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    130, sync.Local, sync.Full, false, [0x08, 0x06]), token);
                await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(
                    130, sync.Local, sync.Full, false, Response(52019)), token);
            }
        }

        // 相同通道号但错误槽位的拒绝不得结束本次尝试，也不能触发下一次握手。
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(129, 127, sync.Full, false, Response(51111)), token);
        if (stage != "sync")
        {
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(130, sync.Local, sync.Full, false,
                new LogicalInner { Kind = 4, Close = new LogicalClose() }), token);
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(130, sync.Local, sync.Full, false, Response(51111)), token);
        }
        if (stage == "sync")
        {
            CollectionAssert.AreEqual(Convert.FromHexString("08021A0408B39603"), Response(status).ToByteArray());
            var packet = XiaomiLyraProtocol.EncodeLogical(129, sync.Local, sync.Full, false, Response(51111));
            var outer = LogicalOuter.Parser.ParseFrom(XiaomiLyraProtocol.Unmesh(packet).Item2);
            outer.Envelope.Frame.Remote += 256;
            await link.SendAsync(XiaomiLyraProtocol.Mesh(2, outer.ToByteArray()), token);
        }
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(129, sync.Local, sync.Full, false, Response(status)), token);
        await ExpectRecentAppsCloseAsync(link, sync.Full, token);
        if (status == 0)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => query.WaitAsync(token));
            return;
        }
        if (status == 52019)
        {
            using var retry = XiaomiLyraAuth.CreateServer(peer, pc.DeviceType, pc.ShortId);
            var second = await AcceptServiceAsync(link, peer, retry, 129, service, token,
                status: 52020, expectedTrust: 0x30, firstExchangeId: stage == "sync" ? 2UL : 3UL);
            Assert.AreNotEqual(sync.Full, second.Full);
            await ExpectRecentAppsCloseAsync(link, second.Full, token);
        }
        var error = await Assert.ThrowsExactlyAsync<XiaomiServiceRejectedException>(() => query.WaitAsync(token));
        Assert.AreEqual(service, error.Service);
        Assert.AreEqual(status == 52019 ? 52020UL : status, error.Status);
    }

    private static async Task ExpectRecentAppsCloseAsync(XiaomiKcpServerLink link, uint full, CancellationToken token)
    {
        var close = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, close.Full);
        Assert.AreEqual((byte)129, close.Remote);
        Assert.IsNotNull(LogicalInner.Parser.ParseFrom(close.Body.Span).Close);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RecentAppsRejectsOtherPcOnEitherEnd(bool receiving)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var local = issuer.CreateAccount(_directory.FullName, receive: receiving);
        using var peer = issuer.CreateAccount(_directory.FullName, receive: !receiving);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(local, (IPEndPoint)endpoint.LocalEndPoint!,
            "回环", token, publishReceive: receiving);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, local, peer, receiving, token);
        await using var client = await connecting;
        var target = new TransferDevice($"{endpoint.LocalEndPoint}/{peer.FullId}", "模拟设备") { StableId = peer.FullId };
        if (receiving)
        {
            var advertised = XiaomiLyraProtocol.BuildNetworkDevice(local, "回环", "127.0.0.1", 1, publishReceive: true);
            Assert.IsFalse(advertised.Services.Any(service => service.Name == "RecentApps"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetRecentAppsAsync(target, token));
        }
        else
        {
            await Assert.ThrowsAsync<TransferDeviceUnavailableException>(() => client.GetRecentAppsAsync(target, token));
        }
    }
}
