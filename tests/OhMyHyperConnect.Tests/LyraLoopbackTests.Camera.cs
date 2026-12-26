using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    private enum CameraReleasePath { Direct, ReverseKcp, ReverseSdk }
    private const byte ReverseCameraSlot = 5;

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public Task CameraPreviewRequiresMatchingSdkPortsAndEncryptedHardwareAndRpc(
        bool plaintextMetadataPort, bool plaintextCommandPort) =>
        RunCameraPreviewAsync(plaintextMetadataPort, plaintextCommandPort, CameraReleasePath.Direct);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CancelledCameraPreviewReceivesReleaseOnReverseHardwareChannel(bool viaSdk) =>
        RunCameraPreviewAsync(false, false, viaSdk ? CameraReleasePath.ReverseSdk : CameraReleasePath.ReverseKcp);

    private async Task RunCameraPreviewAsync(bool plaintextMetadataPort, bool plaintextCommandPort,
        CameraReleasePath releasePath)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = CreateCameraPhone(issuer, pc.Uid);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await using var client = await connecting;
            var peer = new NotificationPeer(link, network, slot, pc, phone, initial, token);
            var device = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "模拟手机")
            {
                StableId = phone.FullId
            };
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var preview = client.PreviewCameraAsync(device, Channel.CreateBounded<CameraLens>(1).Reader,
                new Progress<CameraProgress>(), (_, _) => Assert.Fail(), stop.Token);
            try
            {
                var services = NetworkingEnvelope.Parser.ParseFrom(await peer.ReceiveAsync(0)).Sync.Device.Services;
                var capabilities = new NetworkDevice { ShortId = phone.ShortId, DeviceType = XiaomiCameraHardware.PhoneType };
                foreach (var name in new[] { "distributedHardware", "cameraCommand" })
                {
                    var service = services.Single(item => item.App == "com.milink.service" && item.Name == name);
                    Assert.AreEqual(1UL, service.Status);
                    capabilities.Services.Add(service.Clone());
                }
                await peer.SendAsync(0, XiaomiLyraProtocol.EncodeNetworkingReply(0, 1, capabilities));

                const byte hardwareSlot = 129;
                const byte commandSlot = 130;
                await using var hardware = await AcceptCameraMediaAsync(link, pc, phone,
                    XiaomiCameraHardware.MetadataService, hardwareSlot, 2, plaintextMetadataPort, token);
                const string cameraId = "offline-rear";
                var queryReply = await PrepareHardwareReplyAsync(hardware, phone, cameraId, 3, token);
                await hardware.SendAsync(queryReply, token);
                var bindReply = await PrepareHardwareReplyAsync(hardware, phone, cameraId, 5, token);
                using var reverseAuth = releasePath == CameraReleasePath.Direct
                    ? null : new XiaomiLyraAuth(phone, pc.DeviceType, pc.ShortId);
                await using var reverse = reverseAuth == null
                    ? null : await OpenReverseCameraHardwareAsync(link, phone, reverseAuth, token);
                // 让绑定回执先通过反向 KCP，确保停止预览前接收任务和 SDK 路由已经就绪。
                IXiaomiMediaChannel replies = reverse == null ? hardware : reverse;
                await replies.SendAsync(bindReply, token);

                await using var commands = await AcceptCameraMediaAsync(link, pc, phone,
                    XiaomiCameraHardware.CommandService, commandSlot, 3, plaintextCommandPort, token);
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                await ReplyToCameraRpcAsync("querySupportedVersions", new { code = 0 });
                await ReplyToCameraRpcAsync("open", new { code = 0 });
                await ReplyToCameraRpcAsync("configure", new
                {
                    code = 0, ip = "127.0.0.1", port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    encryptKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
                });
                await ReplyToCameraRpcAsync("startPreview", new { code = 0 });
                // WFD 连接证明两个服务都用正确的 SDK ID 完成关联，且加密配置已被实际采用。
                using var wfd = await listener.AcceptTcpClientAsync(token);
                await stop.CancelAsync();
                await ReplyToCameraRpcAsync("close", new { code = 0 });
                var releaseReply = await PrepareHardwareReplyAsync(hardware, phone, cameraId, 7, token);
                // ReleaseAsync 会捕获读取失败和 2 秒清理超时。先确认正向 KCP 已从预览监听
                // 交给解绑流程，并且在收到反向回执之前仍能处理手机的查询。
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
                if (reverse != null)
                {
                    var query = PhoneHardwareMessage(phone, 3);
                    query.MessageType = 1;
                    query.Sequence = 9;
                    await hardware.SendAsync(query.ToByteArray(), deadline.Token);
                    var answer = CameraHardwareEnvelope.Parser.ParseFrom(await hardware.ReceiveAsync(deadline.Token));
                    Assert.AreEqual(4UL, answer.Operation.Action);
                    Assert.AreEqual(query.Sequence, answer.Sequence);
                    Assert.AreEqual(1UL, answer.Response);
                }
                if (releasePath == CameraReleasePath.ReverseSdk)
                {
                    await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(
                        ReverseCameraSlot, true, reverseAuth!.Encrypt(releaseReply)), deadline.Token);
                }
                else await replies.SendAsync(releaseReply, deadline.Token, waitForAck: false);

                // 先关闭命令，再关闭正向硬件。反向通道提前关闭会打乱顺序。
                foreach (byte remote in new byte[] { commandSlot, hardwareSlot })
                {
                    var closed = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, deadline.Token));
                    Assert.AreEqual(remote, closed.Remote);
                    Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);
                }
                await Assert.ThrowsAsync<OperationCanceledException>(() => preview);
                Assert.IsFalse(client.Disconnected.IsCancellationRequested);

                async Task ReplyToCameraRpcAsync(string method, object result)
                {
                    using var request = JsonDocument.Parse(await commands.ReceiveAsync(token));
                    var rpc = request.RootElement;
                    Assert.AreEqual("rpcCamera." + method, rpc.GetProperty("method").GetString());
                    if (method == "open") Assert.AreEqual(cameraId, rpc.GetProperty("params")[2].GetString());
                    var id = rpc.GetProperty("id").GetInt64();
                    var reply = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
                    await commands.SendAsync(reply, token, waitForAck: method != "close");
                }
            }
            finally
            {
                await stop.CancelAsync();
                await preview.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        });
    }

    private static async Task<XiaomiMediaServer> AcceptCameraMediaAsync(XiaomiKcpServerLink link,
        XiaomiLyraAccount pc, XiaomiLyraAccount phone, string service, byte slot, ulong exchangeId,
        bool plaintextPort, CancellationToken token)
    {
        using var auth = XiaomiLyraAuth.CreateServer(phone, pc.DeviceType, pc.ShortId);
        var sync = await AcceptServiceAsync(link, phone, auth, slot, service, token, firstExchangeId: exchangeId);
        var (kind, frame) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
        Assert.AreEqual((byte)5, kind);
        Assert.AreEqual(slot, frame[0]);
        Assert.AreEqual((byte)1, frame[1]);
        var request = (PeerPortRequest)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(frame.AsSpan(2))).Body!;
        Assert.AreEqual(sync.Full, request.Full);
        Assert.AreEqual(32, request.Key.Length);
        uint sdkId = 4200U + slot;
        var media = XiaomiMediaServer.Bind(IPAddress.Loopback, IPAddress.Loopback, sdkId, request.Key.ToByteArray());
        try
        {
            var response = new PeerPortResponse
            {
                RequestId = request.Id, SdkId = sdkId, Port = (uint)media.Port, Version = 1
            };
            if (plaintextPort)
            {
                // 先送错误回执。若任一回执抢占了请求，错误的 SDK ID 或端口会使真实关联失败。
                Task SendAsync(byte[] control, byte? target = null) =>
                    link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(target ?? sync.Local, false, control), token);
                var stale = response.Clone();
                stale.SdkId++;
                stale.RequestId++;
                await SendAsync(XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray()));
                stale.RequestId = request.Id;
                var wrongSlot = XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray());
                await SendAsync(wrongSlot, slot);
                foreach (int index in new[] { 0, 2, 3, 5 })
                {
                    var malformed = XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray());
                    malformed[index]++;
                    await SendAsync(malformed);
                }
                await SendAsync(XiaomiLyraClient.BuildChannelControl(3, [0x08, 0x80]));
                stale.SdkId = 0;
                await SendAsync(XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray()));
                stale.SdkId = sdkId + 1;
                foreach (uint port in new[] { 0U, 65536U })
                {
                    stale.Port = port;
                    await SendAsync(XiaomiLyraClient.BuildChannelControl(3, stale.ToByteArray()));
                }
            }

            var body = response.ToByteArray();
            if (plaintextPort && service == XiaomiCameraHardware.MetadataService)
            {
                // 实测只知道 SDK 载荷长 65 字节。用合成的未知字段 15 覆盖相同长度的扩展应答。
                var extra = 65 - 16 - body.Length - 2;
                body = [.. body, 0x7a, checked((byte)extra), .. new byte[extra]];
            }
            var reply = XiaomiLyraClient.BuildChannelControl(3, body);
            await link.SendAsync(XiaomiLyraProtocol.EncodeSdkData(sync.Local, !plaintextPort,
                plaintextPort ? reply : auth.Encrypt(reply)), token);
            await media.AcceptAssociationAsync(token);
            return media;
        }
        catch
        {
            await media.DisposeAsync();
            throw;
        }
    }

    private static async Task<XiaomiMediaClient> OpenReverseCameraHardwareAsync(XiaomiKcpServerLink link,
        XiaomiLyraAccount phone, XiaomiLyraAuth auth, CancellationToken token)
    {
        const uint full = 0x345678;
        const string service = XiaomiCameraHardware.MetadataService;
        await link.SendAsync(XiaomiLyraProtocol.EncodeServiceSync(ReverseCameraSlot, full, service,
            XiaomiLyraProtocol.PairTrust, 10_000, phone.Uid), token);
        var sync = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, sync.Full);
        Assert.AreEqual(ReverseCameraSlot, sync.Remote);
        Assert.AreEqual(service, LogicalInner.Parser.ParseFrom(sync.Body.Span).Sync.Service);
        var payload = auth.ClientNotify();
        while (!auth.Complete)
        {
            await link.SendAsync(XiaomiLyraProtocol.EncodeAuthExchange(
                sync.Remote, sync.Local, full, payload, 73), token);
            var response = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(full, response.Full);
            payload = auth.Handle(LogicalInner.Parser.ParseFrom(response.Body.Span).Auth.Payload.Span)!;
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var port = new PeerPortRequest { Id = 42, Full = full, Version = 1, Key = ByteString.CopyFrom(key) };
        var request = new LogicalInner
        {
            Kind = 1,
            ServiceRequest = new ServiceRequest
            {
                Service = service, Trust = XiaomiLyraProtocol.PairTrust, Version = 1,
                UserData = new UserInfo { QuickPeerPort = port.ToByteString() }.ToByteString()
            }
        };
        await link.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            sync.Remote, sync.Local, full, true, auth.Encrypt(request.ToByteArray())), token);
        var accepted = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
        Assert.AreEqual(full, accepted.Full);
        Assert.AreEqual(0UL, LogicalInner.Parser.ParseFrom(auth.Decrypt(accepted.Body.Span)).ServiceResponse.Status);
        var (kind, control) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
        Assert.AreEqual((byte)5, kind);
        Assert.AreEqual(ReverseCameraSlot, control[0]);
        var reply = (PeerPortResponse)XiaomiLyraClient.ParseChannelControl(auth.Decrypt(control.AsSpan(2))).Body!;
        Assert.AreEqual(port.Id, reply.RequestId);
        return await XiaomiMediaClient.ConnectAsync(IPAddress.Loopback, IPAddress.Loopback,
            checked((ushort)reply.Port), reply.SdkId, key, token);
    }

    private static CameraHardwareEnvelope PhoneHardwareMessage(XiaomiLyraAccount phone, ulong action) => new()
    {
        Version = 1, Sender = phone.ShortId, Category = "CATEG:com.xiaomi.dist.hardware.service:hardware_service:cmd",
        Operation = new CameraHardwareOperation
        {
            Code = 4000011, Action = action, DeviceType = XiaomiCameraHardware.PhoneType, Service = "HardwareService"
        }
    };

    private static async Task<byte[]> PrepareHardwareReplyAsync(XiaomiMediaServer media, XiaomiLyraAccount phone,
        string cameraId, ulong action, CancellationToken token)
    {
        var request = CameraHardwareEnvelope.Parser.ParseFrom(await media.ReceiveAsync(token));
        Assert.AreEqual(action, request.Operation.Action);
        Assert.AreEqual(3000011UL, request.Operation.Code);
        if (action != 3) Assert.AreEqual(cameraId, request.Operation.Devices.Single().Id);
        var reply = PhoneHardwareMessage(phone, action + 1);
        reply.MessageType = action == 3 ? 2UL : 0UL;
        reply.Operation.Count = 1;
        reply.Operation.Devices.Add(new CameraHardware
        {
            Id = cameraId, Kind = 0, DeviceId = phone.ShortId, DeviceType = 1
        });
        if (action == 3)
        {
            reply.Sequence = request.Sequence;
            reply.Response = 1;
        }
        else reply.Operation.Status = 4;
        return reply.ToByteArray();
    }

    // 正式本机身份只支持 PC 和 OTHER_PC。离线签发手机证书，沿用完整的对端身份校验。
    private XiaomiLyraAccount CreateCameraPhone(TestXiaomiAuthority issuer, string uid)
    {
        const string deviceId = "offline-camera-phone";
        const int type = XiaomiCameraHardware.PhoneType;
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = XiaomiLyraAccount.DeviceSubject(uid, XiaomiLyraAccount.DeviceHash(deviceId), type);
        var certificate = issuer.Issue(new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256));
        return CreatePhoneAccount(_directory.FullName, uid, deviceId, type, key,
            X509Certificate2.CreateFromPem(issuer.IssuerPem), certificate);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern XiaomiLyraAccount CreatePhoneAccount(string directory, string uid, string deviceId,
        int deviceType, ECDsa key, X509Certificate2 cert2, X509Certificate2 cert3);
}
