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
    private static DeviceService SharedChannel() => new()
    {
        App = "com.milink.service", Name = "shared_channel", Status = 1, Data = ByteString.CopyFrom([1])
    };

    [TestMethod]
    [DataRow("standalone")]
    [DataRow("reply")]
    [DataRow("reject")]
    [DataRow("wrong-caller")]
    [DataRow("withdraw")]
    [DataRow("cancel")]
    [DataRow("timeout")]
    public async Task DevicePowerUsesOneAuthenticatedChannelAndLeavesClipboardRunning(string outcome)
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var pc = await account.OpenAsync(false, token);
        // 两份独立签发的离线 PC 测试身份，第二份在回环中提供手机端的共享通道服务。
        using var peer = issuer.Authority.CreateAccount(_directory.FullName, receive: false, pc.Uid);
        using var endpoint = Bind();
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{peer.FullId}", "模拟手机") { StableId = peer.FullId };
        var transport = new XiaomiTransferTransport(account);
        IDevicePowerTransport power = transport;
        var clipboard = new FakeClipboard();
        await using var session = new DeviceSession(device, transport, clipboard);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var standalone = outcome == "standalone";
        var syncing = standalone ? null : session.StartClipboardAsync(() => ready.SetResult());
        var firstQuery = standalone ? power.GetDevicePowerAsync(device, cancel.Token) : null;
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, peer, false, token, async (network, slot, announced) =>
        {
            Assert.AreEqual((ulong)XiaomiLyraProtocol.PcDeviceType, announced.DeviceType);
            Assert.AreEqual(SharedChannel(), announced.Services.Single(s => s.Name == "shared_channel"));
            if (syncing != null)
            {
                await ready.Task.WaitAsync(token);
                Assert.IsNull(await power.GetDevicePowerAsync(device with { StableId = pc.FullId }, token));
            }

            var query = firstQuery ?? power.GetDevicePowerAsync(device, cancel.Token);
            using var auth = XiaomiLyraAuth.CreateServer(peer, pc.DeviceType, pc.ShortId);
            var rpc = await AcceptServiceAsync(link, peer, auth, 129, "com.milink.service:shared_channel", token,
                status: outcome == "reject" ? 1UL : 0UL);
            if (outcome == "reject")
            {
                Assert.IsNull(await query.WaitAsync(TimeSpan.FromSeconds(2), token));
            }
            else
            {
                var (kind, control) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
                Assert.AreEqual((byte)5, kind);
                Assert.AreEqual((byte)129, control[0]);
                Assert.AreEqual((byte)1, control[1]);
                var request = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(control.AsSpan(2))).Body!;
                Assert.AreEqual(rpc.Full, request.Full);
                const uint sdk = 4281;
                await using var media = XiaomiMediaServer.Bind(IPAddress.Loopback, IPAddress.Loopback,
                    sdk, request.Key.ToByteArray());
                var port = new PeerPortResponse
                {
                    RequestId = request.Id, SdkId = sdk, Port = (uint)media.Port, Version = 1
                };
                // 明文端口应答中的错误 SDK ID 必须被忽略。
                var plain = port.Clone();
                plain.SdkId++;
                await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(rpc.Local, false,
                    XiaomiLyraClient.BuildChannelControl(3, plain.ToByteArray())), token);
                var reply = XiaomiLyraClient.BuildChannelControl(3, port.ToByteArray());
                await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(rpc.Local, true, auth.Encrypt(reply)), token);
                await media.AcceptAssociationAsync(token);
                Assert.AreEqual("020080", Convert.ToHexString(await media.ReceiveAsync(token)));
                Assert.IsNull(await power.GetDevicePowerAsync(device, token));

                switch (outcome)
                {
                    case "standalone":
                    case "reply":
                        await media.SendAsync(Convert.FromHexString("0501804C01000000000000"), token, waitForAck: false);
                        Assert.AreEqual(new DevicePower(76, true), await query.WaitAsync(token));
                        break;
                    case "wrong-caller":
                        await media.SendAsync(Convert.FromHexString("0601804C01"), token, waitForAck: false);
                        Assert.IsNull(await query.WaitAsync(TimeSpan.FromSeconds(2), token));
                        break;
                    case "withdraw":
                        var remaining = new NetworkDevice { ShortId = peer.ShortId };
                        remaining.Services.Add(new DeviceService { App = "com.milink.service", Name = "universalClipboard" });
                        var update = XiaomiLyraProtocol.EncodeNetworkingReply(0, 2, remaining);
                        await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(
                            slot, true, network.Encrypt([0, .. update])), token);
                        Assert.IsNull(await query.WaitAsync(TimeSpan.FromSeconds(2), token));
                        Assert.IsNull(await power.GetDevicePowerAsync(device, token));
                        break;
                    case "cancel":
                        await cancel.CancelAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(() => query.WaitAsync(token));
                        break;
                    case "timeout":
                        Assert.IsNull(await query.WaitAsync(TimeSpan.FromSeconds(6), token));
                        break;
                }
            }
            var close = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(rpc.Full, close.Full);
            Assert.AreEqual((byte)129, close.Remote);
            Assert.IsNotNull(LogicalInner.Parser.ParseFrom(close.Body.Span).Close);
            if (syncing == null) return;
            var text = XiaomiClipboardProtocol.EncodeTopic(1, ByteString.CopyFromUtf8("剪贴板仍可用"));
            await link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(slot, true, network.Encrypt([1, .. text])), token);
            Assert.AreEqual("剪贴板仍可用", await clipboard.Changes.Reader.ReadAsync(token));
            session.StopClipboard();
            Assert.IsNull(await syncing.WaitAsync(token));
        }, peerService: SharedChannel());
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    public async Task DevicePowerSkipsMissingServiceAndOtherPc(bool receiving, bool otherPc, bool advertised)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var local = issuer.CreateAccount(_directory.FullName, receive: receiving);
        using var peer = issuer.CreateAccount(_directory.FullName, receive: otherPc);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(local, (IPEndPoint)endpoint.LocalEndPoint!,
            "回环", token, publishReceive: receiving);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, local, peer, receiving, token, peerService: advertised ? SharedChannel() : null);
        await using var client = await connecting;
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{peer.FullId}", "模拟设备") { StableId = peer.FullId };
        var announced = XiaomiLyraProtocol.BuildNetworkDevice(local, "回环", "127.0.0.1", 1, publishReceive: receiving);
        Assert.AreEqual(!receiving, announced.Services.Any(s => s.Name == "shared_channel"));
        Assert.IsNull(await client.GetDevicePowerAsync(device, token).WaitAsync(TimeSpan.FromSeconds(1), token));
        using var silent = CancellationTokenSource.CreateLinkedTokenSource(token);
        silent.CancelAfter(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<OperationCanceledException>(() => ReceiveServiceAsync(link, silent.Token));
    }
}
