// 参考 HyperClix 37d8b46 (MIT) session/actor/command.rs，优先领取手机已建好的 CAST 通道。
using System.Diagnostics;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using Hyperclix.Proto.Mirror;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    // 每条 PC 主连接最多保留一个尚未领取的 CAST。领取方等待后台心跳退出后独占通道。
    private Task _incomingCastTask = Task.CompletedTask;
    private PendingCast? _incomingCast;
    private bool _openingCast;

    internal enum CastPreparation { Failed, Standby, DirectRejected }

    private sealed class PendingCast(XiaomiLogical logical)
    {
        internal XiaomiLogical Logical { get; } = logical;
        internal CancellationToken Closed { get; } = logical.Closed;
        internal long Started { get; } = Stopwatch.GetTimestamp();
        internal CompletedScreenRequest? LastRequest { get; set; }
        internal TaskCompletionSource<CastPreparation> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal XiaomiCastSession? Session { get; set; }
    }

    private bool CastInUse => _openingCast || _logicals.Values.Any(
        logical => logical.Service == XiaomiLyraProtocol.CastService && logical != _incomingCast?.Logical);

    private void TryAcceptIncomingCast(LogicalDecoded frame, LogicalSync sync)
    {
        MediaTrace.Log.Packet($"CAST <- SYNC trust={sync.Trust} receive={_publishReceive} inline={!sync.Cache.IsEmpty}");
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _networking.Closed.IsCancellationRequested ||
            sync.Trust is not (XiaomiLyraProtocol.PairTrust or XiaomiLyraProtocol.CastTrust))
            return;

        lock (_channelsGate)
        {
            if (_incomingCast != null || CastInUse || _lifecycle.IsCancellationRequested)
            {
                MediaTrace.Log.Packet("CAST incoming busy");
                return;
            }
            var incoming = RegisterIncoming(frame, sync);
            if (incoming == null) return;
            var pending = new PendingCast(incoming);
            _incomingCast = pending;
            _incomingCastTask = Task.Run(() => PrepareIncomingCastAsync(pending, sync));
        }
    }

    private async Task PrepareIncomingCastAsync(PendingCast pending, LogicalSync sync)
    {
        var logical = pending.Logical;
        var closed = pending.Closed;
        var lanFallback = false;
        try
        {
            var channel = await TryAcceptMediaAsync(logical, sync, _lifecycle.Token);
            if (channel == null)
            {
                lanFallback = true;
                return;
            }
            MediaTrace.Log.Packet("CAST incoming KCP ready");
            var session = new XiaomiCastSession(channel, () => _notificationInbox?.Writer,
                () => IncomingCastHandshake(logical),
                (sessionId, arrived) => OfferScreen(pending, channel, sessionId, arrived));
            // HyperClix actor/sdk.rs 在媒体关联完成时就开始保活。只有用户领取后才打开桌面。
            using var standby = CancellationTokenSource.CreateLinkedTokenSource(closed);
            var heartbeat = XiaomiCastSession.HeartbeatAsync(channel, standby.Token);
            var reading = session.ListenAsync();
            pending.Ready.TrySetResult(CastPreparation.Standby);
            var completed = await Task.WhenAny(pending.Claimed.Task, heartbeat, reading);
            await standby.CancelAsync();
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (completed == pending.Claimed.Task && !closed.IsCancellationRequested &&
                !heartbeat.IsFaulted && !reading.IsCompleted)
                pending.Session = session;
            else
                await session.DisposeAsync();
        }
        catch (Exception error)
        {
            // 手机撤回或认证失败时，入站握手已清理自己的通道。
            MediaTrace.Log.Packet($"CAST incoming closed phase={logical.Phase} status={logical.Rejection?.Status ?? 0} " +
                $"cancelled={_lifecycle.IsCancellationRequested} error={error.GetType().Name}");
        }
        finally
        {
            lock (_channelsGate)
            {
                _incomingCast = null;
                if (lanFallback) OfferScreen(null, null, null, pending.Started);
            }
            // 先移除旧路由并合并本次探测，才允许已确认的邀请继续领取。
            pending.Ready.TrySetResult(lanFallback ? CastPreparation.DirectRejected : CastPreparation.Failed);
        }
    }

    private bool IsScreenPeer() =>
        !_publishReceive && _account.DeviceType == XiaomiLyraProtocol.PcDeviceType &&
        _peerType is 1 or 2 && !_lifecycle.IsCancellationRequested &&
        _networking is { Phase: 3, Auth.Complete: true } && !_networking.Closed.IsCancellationRequested &&
        PeerFullId != _account.FullId;

    private bool IsAuthenticatedCast(XiaomiLogical logical) =>
        IsScreenPeer() && logical.Service == XiaomiLyraProtocol.CastService &&
        logical.Auth is { Complete: true } auth && !logical.Closed.IsCancellationRequested &&
        auth.PeerFullId == PeerFullId;

    private ProtoHandshake? IncomingCastHandshake(XiaomiLogical logical)
    {
        if (!IsAuthenticatedCast(logical) || string.IsNullOrWhiteSpace(_deviceName))
            return null;

        // 与当前 Lyra 连接通告的 PC 身份、名称一致。只报告已实现的第一版输入和控制协议。
        var reply = new ProtoHandshake
        {
            MouseVersion = 1,
            KeyboardVersion = 1,
            ControlVersion = 1,
            FeatureVersion = 1,
            Os = ByteString.CopyFromUtf8("windows"),
            DeviceName = ByteString.CopyFromUtf8(_deviceName),
            Manufacturer = 1, // OTHER
            DeviceId = ByteString.CopyFromUtf8(_account.FullId)
        };
        // 本客户端将程序集版本 X.Y.Z 按 XYYZZ 编为整数，超出两位的分量不截断。
        if (typeof(XiaomiLyraClient).Assembly.GetName().Version is { Minor: <= 99, Build: >= 0 and <= 99 } version)
            reply.AppVersion = (uint)(version.Major * 10000 + version.Minor * 100 + version.Build);
        return reply;
    }

    private async Task<XiaomiCastSession> OpenCastSessionAsync(CancellationToken token, ScreenRequest? request)
    {
        PendingCast? pending;
        Task preparation;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (request is { Source: null } && !CanOfferLanCast()) throw ExpiredInvitation();
            Task? wait;
            lock (_channelsGate)
            {
                token.ThrowIfCancellationRequested();
                _lifecycle.Token.ThrowIfCancellationRequested();
                wait = _relayCastReleased?.Task.WaitAsync(token);
                if (wait == null && CastInUse) throw new InvalidOperationException("该设备已在投屏。");
                if (wait == null && request != null) wait = ClaimScreenOrWait(request, started, token);
                if (wait == null)
                {
                    _openingCast = true;
                    pending = _incomingCast;
                    preparation = _incomingCastTask;
                    break;
                }
            }
            // 等接力通道释放或本次探测收尾后，重新核对连接和邀请，再原子领取。
            await wait;
        }
        try
        {
            if (pending != null)
            {
                // 点击常与手机的 KCP 关联交错，留出两个端点完成首包确认的时间。
                try
                {
                    await pending.Ready.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
                    pending.Claimed.TrySetResult();
                    await preparation;
                    if (pending.Session != null) return pending.Session;
                }
                catch (TimeoutException)
                {
                    pending.Logical.Complete();
                }
            }
            // 已获确认的手机邀请只属于原通道，断开后不能改为本机主动开屏。
            if (request?.Source != null) throw ExpiredInvitation();
            token.ThrowIfCancellationRequested();
            _lifecycle.Token.ThrowIfCancellationRequested();
            var trust = request == null ? XiaomiLyraProtocol.PairTrust : XiaomiLyraProtocol.CastTrust;
            var channel = await OpenMediaAsync(XiaomiLyraProtocol.CastService, trust, [], token);
            return new XiaomiCastSession(channel, () => _notificationInbox?.Writer);
        }
        finally
        {
            lock (_channelsGate) _openingCast = false;
        }
    }
}
