using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private XiaomiRelayQuery? _relayQuery;
    private TaskCompletionSource? _relayCastReleased;

    // 通道由主连接创建，绑定逻辑通道对象，避免槽位重用或换通道后继续投递。
    sealed partial class ServiceChannel
    {
        internal XiaomiLogical RelaySource => logical;
        internal XiaomiRelayQuery? RelayQuery
        {
            get
            {
                var query = Volatile.Read(ref owner._relayQuery);
                if (query == null || query.Finished || query.Source != logical || logical.Closed.IsCancellationRequested)
                    return null;
                return logical.Auth is { Complete: true } auth && auth.PeerFullId == owner.PeerFullId ? query : null;
            }
        }
    }

    internal static XiaomiRelayQuery? GetRelayQuery(IXiaomiMediaChannel channel) =>
        (channel as ServiceChannel)?.RelayQuery;

    internal Task<AppRelayPreview?> GetAppRelayAsync(TransferDevice device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _peerType == XiaomiLyraProtocol.OtherPcDeviceType ||
            PeerFullId == _account.FullId || device.Id != $"{_endpoint}/{PeerFullId}" ||
            (device.StableId != device.Id && device.StableId != PeerFullId))
            throw new TransferDeviceUnavailableException();

        lock (_channelsGate)
        {
            token.ThrowIfCancellationRequested();
            _lifecycle.Token.ThrowIfCancellationRequested();
            if (_relayCastReleased != null) throw new InvalidOperationException("正在获取应用接力。");
            var source = _logicals.Values.FirstOrDefault(item => item.Service == XiaomiLyraProtocol.CastService &&
                item.Trust is XiaomiLyraProtocol.PairTrust or XiaomiLyraProtocol.CastTrust &&
                !item.Closed.IsCancellationRequested);
            // 复用已存在的备用或投屏通道。其原有读取任务继续负责分帧和心跳。
            if (source != null) return ObserveRelayAsync(source, token);
            if (CastInUse || _incomingCast != null)
                throw new InvalidOperationException("投屏通道正在切换，请稍后重试。");
            _openingCast = true;
            _relayCastReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return ReadTemporaryRelayAsync(token);
    }

    private async Task<AppRelayPreview?> ObserveRelayAsync(XiaomiLogical source, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, source.Closed);
        var query = new XiaomiRelayQuery(source);
        if (Interlocked.CompareExchange(ref _relayQuery, query, null) != null)
            throw new InvalidOperationException("正在获取应用接力。");
        try
        {
            var preview = await query.WaitAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            return preview;
        }
        finally { Volatile.Write(ref _relayQuery, null); }
    }

    private async Task<AppRelayPreview?> ReadTemporaryRelayAsync(CancellationToken token)
    {
        try
        {
            // 只有用户点击且没有可复用的 CAST 时才建链。只运行待机读取和心跳，不请求桌面。
            var channel = (ServiceChannel)await OpenMediaAsync(
                XiaomiLyraProtocol.CastService, XiaomiLyraProtocol.PairTrust, [], token);
            await using var session = new XiaomiCastSession(channel, () => _notificationInbox?.Writer);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var query = ObserveRelayAsync(channel.RelaySource, stop.Token);
            var heartbeat = XiaomiCastSession.HeartbeatAsync(channel, stop.Token);
            var reading = session.ListenAsync();
            try
            {
                var completed = await Task.WhenAny(query, reading, heartbeat);
                if (completed == query) return await query;
                await completed;
                throw new EndOfStreamException("手机已结束应用接力。");
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(query, heartbeat).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            lock (_channelsGate)
            {
                _openingCast = false;
                _relayCastReleased!.TrySetResult();
                _relayCastReleased = null;
            }
        }
    }
}
