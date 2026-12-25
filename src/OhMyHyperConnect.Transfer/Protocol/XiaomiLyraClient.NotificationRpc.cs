using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    sealed partial class ServiceChannel
    {
        internal long? NotificationStartedAt => (media as XiaomiMediaServer)?.NotificationStartedAt;
    }

    private sealed class NotificationRpcSession(Channel<XiaomiNotifications.Packet> inbox, CancellationToken token)
    {
        internal Channel<XiaomiNotifications.Packet> Inbox { get; } = inbox;
        internal CancellationToken Token { get; } = token;
        internal bool Receiving { get; set; }
        internal volatile bool HasUnsubscribe;
        internal XiaomiLogical? Incoming { get; set; }
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private NotificationRpcSession? _notificationRpc;
    private bool _notificationRpcAvailable;

    private void UpdateNotificationRpcCapability(NetworkDevice device)
    {
        var available = _peerType is 1 or 2 &&
            (!device.HasDeviceType || device.DeviceType == (ulong)_peerType) &&
            (device.ShortId.Length != 0 || !device.FullId.IsEmpty) &&
            (device.ShortId.Length == 0 || device.ShortId.Equals(_peerShort, StringComparison.OrdinalIgnoreCase)) &&
            (device.FullId.IsEmpty || Ascii.EqualsIgnoreCase(device.FullId.Span, PeerFullId)) &&
            (device.AccountId.IsEmpty || Ascii.EqualsIgnoreCase(device.AccountId.Span, _account.AccountId)) &&
            XiaomiNotificationRpc.IsAdvertisedByPhone(device);
        lock (_channelsGate)
        {
            _notificationRpcAvailable = available;
            if (!available) _notificationRpc?.Incoming?.Complete();
        }
    }

    // 由订阅的单读者在更新逐应用确认时调用。小爱和 CAST 的已转发包不能开启这条线路。
    private void SetNotificationRpcReceiving(NotificationRpcSession session, bool receiving)
    {
        lock (_channelsGate)
        {
            if (_notificationRpc != session || session.Receiving == receiving) return;
            session.Receiving = receiving;
            if (receiving) session.HasUnsubscribe = false;
            else session.Incoming?.Complete();
        }
    }

    private bool CanReceiveNotificationRpc(NotificationRpcSession session, string service) =>
        _notificationRpc == session && _notificationInbox == session.Inbox && session.Receiving &&
        !session.Token.IsCancellationRequested && !_lifecycle.IsCancellationRequested &&
        !_publishReceive && _account.DeviceType == XiaomiLyraProtocol.PcDeviceType &&
        _networking is { Phase: 3, Auth.Complete: true } && !_networking.Closed.IsCancellationRequested &&
        PeerFullId != _account.FullId && _notificationRpcAvailable &&
        XiaomiNotificationRpc.IsAdvertisedLocally(_ownDevice, service);

    private void TryAcceptIncomingNotificationRpc(LogicalDecoded frame, LogicalSync sync)
    {
        MediaTrace.Log.Packet($"Notifications <- RPC SYNC trust={sync.Trust} timeout={sync.TimeoutMs} available={_notificationRpcAvailable}");
        if (frame.Local == 0 || sync.Trust is not (0x10 or 0x28 or 0x30) ||
            !XiaomiNotificationRpc.IsTimeoutSupported(sync.TimeoutMs)) return;

        lock (_channelsGate)
        {
            if (_notificationRpc is not { } session || !session.Work.IsCompleted ||
                !CanReceiveNotificationRpc(session, sync.Service)) return;
            var incoming = RegisterIncoming(frame, sync);
            if (incoming == null) return;
            session.Incoming = incoming;
            session.Work = Task.Run(() => ServeNotificationRpcAsync(session, incoming, sync));
        }
    }

    private bool IsCurrentNotificationRpc(NotificationRpcSession session, XiaomiLogical logical) =>
        CanReceiveNotificationRpc(session, logical.Service) && session.Incoming == logical &&
        _logicals.GetValueOrDefault(logical.Full) == logical && !logical.Closed.IsCancellationRequested &&
        logical.Remote != 0 && logical.Auth is { Complete: true } auth && auth.PeerFullId == PeerFullId;

    private void AuthorizeNotificationRpc(XiaomiLogical logical, ServiceRequest request, bool upgrade)
    {
        lock (_channelsGate)
        {
            if (_notificationRpc is not { } session || !IsCurrentNotificationRpc(session, logical) ||
                logical.Phase != 0 || request.Trust != logical.Trust || upgrade || request.Flag != 1 ||
                request.Medium != 0 && (request.Medium & XiaomiLyraProtocol.MediumLan) == 0 ||
                !XiaomiNotificationRpc.IsTimeoutSupported(request.TimeoutMs))
                throw new InvalidDataException("通知通道的服务请求与当前设备或授权不匹配。");
        }
    }

    private async Task ServeNotificationRpcAsync(NotificationRpcSession session, XiaomiLogical logical, LogicalSync sync)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token, logical.Closed);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var media = await AcceptMediaAsync(logical, sync, timeout.Token);
            MediaTrace.Log.Packet("Notifications RPC ready");
            var idle = TimeSpan.FromMinutes(10);
            timeout.CancelAfter(idle);
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var payload = await media.ReceiveAsync(timeout.Token);
                XiaomiNotificationRpc.Message? message;
                try { message = XiaomiNotificationRpc.Read(payload, session.HasUnsubscribe); }
                finally { CryptographicOperations.ZeroMemory(payload); }
                if (message is not { } incoming) continue;

                lock (_channelsGate)
                {
                    if (timeout.IsCancellationRequested || logical.Phase != 3 || !IsCurrentNotificationRpc(session, logical))
                    {
                        if (incoming.Packet is { } stale) CryptographicOperations.ZeroMemory(stale.Data);
                        return;
                    }
                    // 和主题消息共用队列、密钥、逐包确认和去重。撤权优先于可选的 RPC 回执。
                    if (incoming.Packet is { } packet)
                    {
                        if (media is ServiceChannel { NotificationStartedAt: { } started })
                            packet = packet with { Arrived = started };
                        packet.WriteTo(session.Inbox.Writer);
                        if (incoming.Revoked) session.Receiving = false;
                    }
                }
                if (incoming.RequestId is { } id)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    await media.SendAsync(XiaomiNotificationRpc.Reply(id), timeout.Token);
                }
                if (incoming.Revoked) return;
                timeout.CancelAfter(idle);
            }
        }
        catch (Exception error)
        {
            // 单独撤回、超时或无效帧只结束本条被动通道，主连接上的订阅仍由原状态机管理。
            MediaTrace.Log.Packet($"Notifications RPC closed {error.GetType().Name} hr=0x{error.HResult:X8}");
        }
        finally
        {
            lock (_channelsGate) session.Incoming = null;
        }
    }
}
