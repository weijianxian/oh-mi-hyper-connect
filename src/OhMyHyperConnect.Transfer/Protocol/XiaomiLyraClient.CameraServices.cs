using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    // 反向元数据和 cameraP2P 各限一条，仅接受当前预览所绑定手机的配对级加密服务。
    private sealed class CameraLinks(XiaomiCameraHardware hardware, CancellationTokenSource lifetime,
        CancellationToken preview)
    {
        internal XiaomiCameraHardware Hardware { get; } = hardware;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal CancellationToken Preview { get; } = preview;
        internal TaskCompletionSource Available { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Metadata { get; set; } = Task.CompletedTask;
        internal Task Peer { get; set; } = Task.CompletedTask;
        internal CameraMetadataRoute? Incoming { get; set; }
        internal CameraMetadataRoute? Outgoing { get; set; }
        internal bool Closing { get; set; }

        internal void Revoke()
        {
            try { Lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed class CameraMetadataRoute(XiaomiLogical logical)
    {
        internal XiaomiLogical Logical { get; } = logical;
        internal Channel<CameraHardwareEnvelope> Requests { get; } = Channel.CreateBounded<CameraHardwareEnvelope>(4);
    }

    private CameraLinks? _cameraLinks;
    private bool _cameraAvailable;

    private void UpdateCameraCapability(NetworkDevice device)
    {
        if (_publishReceive || _peerType != XiaomiCameraHardware.PhoneType) return;
        var metadata = false;
        var command = false;
        bool valid = device.DeviceType is (0 or XiaomiCameraHardware.PhoneType)
            && (device.ShortId.Length == 0 || device.ShortId.Equals(_peerShort, StringComparison.OrdinalIgnoreCase))
            && (device.FullId.IsEmpty || Ascii.EqualsIgnoreCase(device.FullId.Span, PeerFullId));
        foreach (var service in device.Services)
        {
            if (service.App != "com.milink.service" || service.Name is not ("distributedHardware" or "cameraCommand"))
                continue;
            if (service.HasStatus && service.Status != 1) valid = false;
            if (service.Name == "distributedHardware") metadata = true;
            else command = true;
        }

        CameraLinks? revoked;
        lock (_channelsGate)
        {
            _cameraAvailable = valid && command && metadata;
            MediaTrace.Log.Packet($"Camera <- services valid={valid} distributedHardware={metadata} cameraCommand={command}");
            if (_cameraLinks is not { Closing: false } current) return;
            if (_cameraAvailable)
            {
                current.Available.TrySetResult();
                return;
            }
            if (!current.Available.Task.IsCompleted) return;
            revoked = current;
        }
        revoked.Revoke();
    }

    private Task AdvertiseCameraAsync(bool enabled, CancellationToken token)
    {
        // 先在同一锁内替换服务快照，再经 SendDeviceInfoAsync 串行发送最新版本。
        lock (_channelsGate)
        {
            var device = _ownDevice.Clone();
            for (int i = device.Services.Count - 1; i >= 0; i--)
            {
                var item = device.Services[i];
                if (item.App == "com.milink.service" && item.Name is "distributedHardware" or "cameraCommand" or "cameraP2P")
                    device.Services.RemoveAt(i);
            }
            if (enabled)
            {
                device.Services.Add(new DeviceService { App = "com.milink.service", Name = "cameraP2P", Status = 1 });
                device.Services.Add(new DeviceService { App = "com.milink.service", Name = "distributedHardware", Status = 1 });
                device.Services.Add(new DeviceService
                {
                    App = "com.milink.service", Name = "cameraCommand", Status = 1,
                    Data = ByteString.CopyFrom(1, 1, 1, 1)
                });
            }
            device.ServiceVersion = Math.Max(device.ServiceVersion + 1, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _ownDevice = device;
        }
        MediaTrace.Log.Packet($"Camera -> services enabled={enabled}");
        return SendDeviceInfoAsync(token);
    }

    private void TryAcceptIncomingCamera(LogicalDecoded frame, LogicalSync sync)
    {
        if (sync.Service is not (XiaomiCameraHardware.MetadataService or XiaomiCameraHardware.PeerService) ||
            sync.Trust != XiaomiLyraProtocol.PairTrust || _publishReceive || _networking?.Auth?.Complete != true ||
            _account.DeviceType != XiaomiLyraProtocol.PcDeviceType || _peerType != XiaomiCameraHardware.PhoneType)
            return;

        bool metadata = sync.Service == XiaomiCameraHardware.MetadataService;
        MediaTrace.Log.Service(sync.Service, $"<- SYNC trust={sync.Trust}");
        lock (_channelsGate)
        {
            if (_cameraLinks is not { Closing: false } links || links.Lifetime.IsCancellationRequested ||
                links.Preview.IsCancellationRequested || !(metadata ? links.Metadata : links.Peer).IsCompleted) return;
            var logical = RegisterIncoming(frame, sync);
            if (logical == null) return;
            var work = Task.Run(() => ServeCameraAsync(links, logical, sync));
            if (metadata) links.Metadata = work;
            else links.Peer = work;
        }
    }

    // HyperClix session/actor/data.rs：手机也会通过加密 SDK 帧查询或撤销硬件。
    // 只有已关联的反向硬件通道可使用手机槽位。必须通过该通道的认证并匹配硬件信封，
    // 硬件回执仅交给本次预览的在途请求，其他帧交回原有本地槽位路由。
    private bool TryRouteCameraMetadata(XiaomiDataPacket data)
    {
        const int overhead = 12 + 16; // Lyra nonce 和认证标签。
        if (data is not { Kind: 5, Value: { Encrypted: true } frame } ||
            frame.Payload.Length <= overhead || frame.Payload.Length > XiaomiCameraHardware.MaxMessageBytes + overhead)
            return false;
        CameraLinks? overloaded = null;
        bool handled;
        lock (_channelsGate)
        {
            if (_cameraLinks is not { Closing: false } links || links.Lifetime.IsCancellationRequested)
                return false;
            handled = Deliver(links.Outgoing, false) || Deliver(links.Incoming, true);

            bool Deliver(CameraMetadataRoute? route, bool incoming)
            {
                if (route == null) return false;
                var logical = route.Logical;
                if (logical.Local != frame.Slot && (!incoming || logical.Remote != frame.Slot)) return false;
                if (logical.Phase != 3 || logical.Closed.IsCancellationRequested ||
                    logical.Service != XiaomiCameraHardware.MetadataService || logical.Trust != XiaomiLyraProtocol.PairTrust ||
                    logical.Auth is not { Complete: true } auth || auth.PeerFullId != PeerFullId) return false;
                try
                {
                    var message = links.Hardware.Parse(auth.Decrypt(frame.Payload));
                    if (message == null) return false;
                    if (message.Operation.Action is 4 or 6 or 8)
                    {
                        bool matched = links.Hardware.TryRouteReply(message);
                        MediaTrace.Log.Packet($"Hardware SDK incoming={incoming} action={message.Operation.Action} matched={matched}");
                        return true;
                    }
                    if (message.Operation.Action is not (3 or 7)) return true;
                    // 主连接的读取循环不等待 KCP 应答，积压时停止预览，避免漏掉撤权。
                    if (!route.Requests.Writer.TryWrite(message)) overloaded = links;
                    return true;
                }
                catch (Exception error) when (error is CryptographicException or
                    InvalidProtocolBufferException or InvalidDataException)
                {
                    return false;
                }
            }
        }
        overloaded?.Revoke();
        return handled;
    }

    private async Task MonitorCameraSdkAsync(CameraLinks links, IXiaomiMediaChannel channel,
        CancellationToken token, bool incoming)
    {
        var route = new CameraMetadataRoute(((ServiceChannel)channel).CameraLogical);
        lock (_channelsGate)
        {
            if (incoming) links.Incoming = route;
            else links.Outgoing = route;
        }
        try { await links.Hardware.ServeAsync(channel, token, route.Requests.Reader); }
        finally
        {
            lock (_channelsGate)
            {
                if (incoming) links.Incoming = null;
                else links.Outgoing = null;
            }
            if (!token.IsCancellationRequested) route.Logical.Complete();
        }
    }

    private async Task ServeCameraAsync(CameraLinks links, XiaomiLogical logical, LogicalSync sync)
    {
        try
        {
            var token = links.Preview;
            await using var channel = await AcceptMediaAsync(logical, sync, token);
            if (sync.Service == XiaomiCameraHardware.MetadataService)
            {
                // 只有已完成关联的硬件服务可以在用户停止预览后继续接收解绑回执。
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(links.Lifetime.Token, logical.Closed);
                var sdk = MonitorCameraSdkAsync(links, channel, stop.Token, incoming: true);
                try { await links.Hardware.ServeAsync(channel, stop.Token); }
                finally
                {
                    await stop.CancelAsync();
                    await sdk.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            else
            {
                // 维持关联即可。相机授权、端口和密钥只从出站命令通道获取。
                while (!token.IsCancellationRequested) await channel.ReceiveAsync(token);
            }
        }
        catch (Exception error)
        {
            // 对端可单独结束反向通道，握手与媒体各自负责清理。
            MediaTrace.Log.Service(sync.Service, $"incoming closed {error.GetType().Name} hr=0x{error.HResult:X8}");
        }
    }
}
