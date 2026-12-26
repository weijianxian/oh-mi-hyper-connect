using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private volatile Channel<XiaomiNotifications.Packet>? _notificationInbox;
    private volatile string? _assistantPhone;
    private int _notificationSequence;
    private readonly XiaomiNotifications.ConnectionHistory _notificationHistory = new();

    private void RouteMessageCenter(ReadOnlySpan<byte> data)
    {
        var clipboard = _clipboard;
        var inbox = _notificationInbox;
        if (clipboard == null && inbox == null && !MediaTrace.Log.IsEnabled()) return;

        var arrived = Stopwatch.GetTimestamp();
        var topics = XiaomiMessageCenter.Decode(data, _peerShort, _account.ShortId, out var info);
        if (topics.Count == 0 && MediaTrace.Log.IsEnabled())
            MediaTrace.Log.Packet($"MessageCenter <- receive={_publishReceive} kind={info.Kind} mode={info.Mode} " +
                $"record={info.Record} result={info.Result} bytes={data.Length}");
        if (clipboard != null)
        {
            var advertisements = XiaomiClipboardProtocol.DecodeAdvertisements(topics);
            if (advertisements.Count != 0) clipboard.Topics.Writer.TryWrite(advertisements);
        }
        if (inbox == null) return;
        foreach (var topic in topics)
        {
            if (topic.Data.IsEmpty || topic.Name == XiaomiMessageCenter.Clipboard) continue;
            var phone = topic.Name == XiaomiMessageCenter.Assistant ? _assistantPhone : null;
            MediaTrace.Log.Packet($"Notifications <- topic milink={topic.Name == XiaomiMessageCenter.Notifications} assistant={phone != null} bytes={topic.Data.Length}");
            if (topic.Name != XiaomiMessageCenter.Notifications && phone == null) continue;
            new XiaomiNotifications.Packet(topic.Data.ToArray(), phone) { Arrived = arrived }.WriteTo(inbox.Writer);
        }
    }

    internal async Task SyncNotificationsAsync(IReadOnlyList<string> packages, Action<NotificationSubscription> subscribed,
        Action<PhoneNotification> received, CancellationToken token, ChannelReader<IReadOnlyList<string>>? selections = null)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _networking.Closed.IsCancellationRequested ||
            PeerFullId == _account.FullId)
            throw new NotificationUnavailableException("请使用已认证的电脑连接同步通知。");
        if (!NotificationApps.IsValid(packages)) throw new ArgumentException("请选择有效应用。", nameof(packages));
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token, _networking.Closed);
        // Networking、CAST 和独立通知通道共用收件箱。不可静默挤掉授权撤销事件。
        var inbox = Channel.CreateBounded<XiaomiNotifications.Packet>(new BoundedChannelOptions(32)
        {
            SingleReader = true
        });
        if (Interlocked.CompareExchange(ref _notificationInbox, inbox, null) != null)
            throw new InvalidOperationException("这台设备已在同步通知。");

        var rpc = new NotificationRpcSession(inbox, session.Token);
        lock (_channelsGate) _notificationRpc = rpc;
        var updates = selections == null ? Task.CompletedTask :
            ForwardSelectionsAsync(selections, inbox.Writer, session.Token);
        try
        {
            MediaTrace.Log.Packet($"Notifications start apps={packages.Count} rpc={_notificationRpcAvailable} assistant={_assistantPhone != null} cast={HasCastChannel()}");
            await AdvertiseNotificationsAsync(true, session.Token);
            var notifications = new XiaomiNotifications(PeerFullId, _account.FullId, packages,
                PublishAsync, subscribed, received)
            {
                History = _notificationHistory,
                VerificationChanged = subscribed,
                MiLinkReceivingChanged = receiving => SetNotificationRpcReceiving(rpc, receiving)
            };
            await notifications.RunAsync(inbox.Reader, () => _assistantPhone, session.Token, HasCastChannel);
        }
        finally
        {
            MediaTrace.Log.Packet("Notifications stop");
            await session.CancelAsync();
            inbox.Writer.TryComplete();
            Task incoming;
            lock (_channelsGate) incoming = rpc.Work;
            await incoming;
            lock (_channelsGate) _notificationRpc = null;
            await updates;
            while (inbox.Reader.TryRead(out var packet)) CryptographicOperations.ZeroMemory(packet.Data);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await AdvertiseNotificationsAsync(false, shutdown.Token); }
            catch (Exception) { /* 连接中断时仅清理本地服务快照。 */ }
            finally { _notificationInbox = null; }
        }

        Task PublishAsync(byte[] data, CancellationToken cancellationToken)
        {
            // 主题序号属于主连接，快速开关或切换应用时不能从零重新开始。
            var sequence = (byte)(Interlocked.Increment(ref _notificationSequence) & 15);
            var frame = XiaomiMessageCenter.Publish(XiaomiMessageCenter.Notifications, sequence,
                _account.ShortId, _peerShort, data);
            // 手机没有批次号。只在这次连续授权期间确实发送过退订时接受迟到的退订撤权。
            if (XiaomiNotificationRpc.IsUnsubscribe(data)) rpc.HasUnsubscribe = true;
            return SendNetworkingAsync(1, frame, cancellationToken);
        }
    }

    private static async Task ForwardSelectionsAsync(ChannelReader<IReadOnlyList<string>> selections,
        ChannelWriter<XiaomiNotifications.Packet> inbox, CancellationToken token)
    {
        try
        {
            await foreach (var packages in selections.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                // 手动核对、换选和手机回执由同一读取循环处理，保留排队中的撤权消息。
                var request = packages is NotificationRefresh
                    ? new XiaomiNotifications.Packet([], Refresh: true)
                    : new XiaomiNotifications.Packet([], Selection: packages.ToArray());
                await inbox.WriteAsync(request, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { inbox.TryComplete(error); }
    }

    private Task AdvertiseNotificationsAsync(bool enable, CancellationToken token)
    {
        // 回复对端设备同步请求和剪贴板查询时可能同时序列化服务列表，发布后不再修改快照。
        lock (_channelsGate)
            _ownDevice = XiaomiLyraProtocol.WithNotifications(_ownDevice, enable);
        return SendDeviceInfoAsync(token);
    }

    private bool HasCastChannel()
    {
        lock (_channelsGate)
            return _logicals.Values.Any(logical => logical.Service == XiaomiLyraProtocol.CastService &&
                logical.Phase == 3 && !logical.Closed.IsCancellationRequested);
    }
}
