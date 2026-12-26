using System.Net;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    [TestMethod]
    public async Task RemoteFileControlClosesRejectedChannelsAndStopsAfterTrustLadder()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: false);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token);
        await using var client = await connecting;
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "手机")
        {
            StableId = phone.FullId
        };
        var session = client.RunRemoteFilesAsync(device, new Progress<RemoteFileAccess>(), (_, _) =>
            throw new AssertFailedException("拒绝后不应继续读取文件。"), token);
        foreach (uint trust in new[]
                 {
                     XiaomiLyraProtocol.PairTrust,
                     XiaomiLyraProtocol.SharedTrust,
                     XiaomiLyraProtocol.SameGroupTrust
                 })
        {
            var sync = await RejectRemoteFileServiceAsync(link, pc, phone, 129, trust, 52019, token);
            await ExpectRemoteFileCloseAsync(link, sync.Full, token);
        }

        var error = await Assert.ThrowsExactlyAsync<RemoteFileException>(() => session);
        StringAssert.Contains(error.Message, "手机拒绝了文件连接");
        using var silent = CancellationTokenSource.CreateLinkedTokenSource(token);
        silent.CancelAfter(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => ReceiveServiceAsync(link, silent.Token));
        token.ThrowIfCancellationRequested();
    }

    [TestMethod]
    [DataRow(52017U, "手机未提供文件服务。")]
    [DataRow(15021U, "手机未注册跨设备文件服务（15021）")]
    [DataRow(15014U, "手机无法识别文件连接协议（15014）")]
    public async Task RemoteFileControlDoesNotUpgradeAfterPermanentWireStatus(uint status, string expected)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: false);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token);
        await using var client = await connecting;
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "手机")
        {
            StableId = phone.FullId
        };
        var session = client.RunRemoteFilesAsync(device, new Progress<RemoteFileAccess>(), (_, _) =>
            throw new AssertFailedException("拒绝后不应继续读取文件。"), token);

        LogicalDecoded sync;
        if (status == 52017)
        {
            sync = await RejectRemoteFileServiceAsync(link, pc, phone, 129,
                XiaomiLyraProtocol.PairTrust, status, token);
        }
        else
        {
            // 真机的 DistributedFile 在首次 SYNC 后立即以相同的本地及远端槽位返回明文 Close。
            sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            var request = LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync;
            Assert.AreEqual(XiaomiRemoteFileControl.Service, request.Service);
            Assert.AreEqual(XiaomiLyraProtocol.PairTrust, request.Trust);
            var close = new LogicalInner { Kind = 4, Close = new LogicalClose { Reason = status } };
            await link.SendAsync(XiaomiLyraProtocol.EncodeLogical(sync.Local, sync.Local, sync.Full, false, close), token);
        }
        await ExpectRemoteFileCloseAsync(link, sync.Full, token);

        var error = await Assert.ThrowsExactlyAsync<RemoteFileException>(() => session);
        StringAssert.Contains(error.Message, expected);
        using var silent = CancellationTokenSource.CreateLinkedTokenSource(token);
        silent.CancelAfter(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => ReceiveServiceAsync(link, silent.Token));
        token.ThrowIfCancellationRequested();
    }

    private static async Task<LogicalDecoded> RejectRemoteFileServiceAsync(XiaomiKcpServerLink link,
        XiaomiLyraAccount client, XiaomiLyraAccount peer, byte slot, uint expectedTrust,
        ulong status, CancellationToken token)
    {
        var sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        var request = LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync;
        Assert.AreEqual(XiaomiRemoteFileControl.Service, request.Service);
        Assert.AreEqual(expectedTrust, request.Trust);
        await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSyncReply(
            slot, sync.Local, sync.Full, request.Service, peer.Uid, expectedTrust), token);

        using var auth = XiaomiLyraAuth.CreateServer(peer, client.DeviceType, client.ShortId);
        ulong? exchangeId = null;
        while (!auth.Complete)
        {
            var frame = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(slot, frame.Remote);
            var exchange = LogicalInner.Parser.ParseFrom(frame.Body.Span).Auth;
            if (exchangeId is { } expected) Assert.AreEqual(expected, exchange.Kind);
            else Assert.IsTrue(exchange.Kind > 0, "客户端认证交换编号必须非零。");
            var reply = auth.HandleServer(exchange.Payload.Span)!;
            exchangeId = 42;
            await link.SendAsync(XiaomiLyraProtocol.EncodeAuthExchange(
                slot, sync.Local, sync.Full, reply, exchangeId), token);
        }

        var service = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(slot, service.Remote);
        var clear = LogicalInner.Parser.ParseFrom(auth.Decrypt(service.Body.Span));
        Assert.AreEqual(XiaomiRemoteFileControl.Service, clear.ServiceRequest.Service);
        Assert.AreEqual(expectedTrust, clear.ServiceRequest.Trust);
        var rejected = new LogicalInner
        {
            Kind = 2,
            ServiceResponse = new ServiceResponse { Status = status }
        };
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            slot, sync.Local, sync.Full, true, auth.Encrypt(rejected.ToByteArray())), token);
        return sync;
    }

    private static async Task ExpectRemoteFileCloseAsync(XiaomiKcpServerLink link, uint full,
        CancellationToken token)
    {
        var close = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, close.Full);
        Assert.IsNotNull(LogicalInner.Parser.ParseFrom(close.Body.Span).Close);
    }
}
