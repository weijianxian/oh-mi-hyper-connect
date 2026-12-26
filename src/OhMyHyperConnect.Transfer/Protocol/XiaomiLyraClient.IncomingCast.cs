// 参考 HyperClix 37d8b46 (MIT) session/actor/command.rs，优先领取手机已建好的 CAST 通道。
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

    private sealed class PendingCast(XiaomiLogical logical)
    {
        internal XiaomiLogical Logical { get; } = logical;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal XiaomiCastSession? Session { get; set; }
    }

    private bool CastInUse => _openingCast || _logicals.Values.Any(
        logical => logical.Service == XiaomiLyraProtocol.CastService && logical != _incomingCast?.Logical);

    private void TryAcceptIncomingCast(LogicalDecoded frame, LogicalSync sync)
    {
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _networking.Closed.IsCancellationRequested ||
            sync.Trust is not (XiaomiLyraProtocol.PairTrust or XiaomiLyraProtocol.CastTrust))
            return;

        lock (_channelsGate)
        {
            if (!_incomingCastTask.IsCompleted || CastInUse || _lifecycle.IsCancellationRequested) return;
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
        var closed = logical.Closed;
        try
        {
            var channel = await AcceptMediaAsync(logical, sync, _lifecycle.Token);
            var session = new XiaomiCastSession(channel, () => _notificationInbox?.Writer,
                () => IncomingCastHandshake(logical));
            // HyperClix actor/sdk.rs 在媒体关联完成时就开始保活。只有用户领取后才打开桌面。
            using var standby = CancellationTokenSource.CreateLinkedTokenSource(closed);
            var heartbeat = XiaomiCastSession.HeartbeatAsync(channel, standby.Token);
            var reading = session.ListenAsync();
            pending.Ready.TrySetResult();
            var completed = await Task.WhenAny(pending.Claimed.Task, heartbeat, reading);
            await standby.CancelAsync();
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (completed == pending.Claimed.Task && !closed.IsCancellationRequested &&
                !heartbeat.IsFaulted && !reading.IsCompleted)
                pending.Session = session;
            else
                await session.DisposeAsync();
        }
        catch (Exception)
        {
            // 手机撤回或认证失败时，入站握手已清理自己的通道。
        }
        finally
        {
            lock (_channelsGate) _incomingCast = null;
            pending.Ready.TrySetResult();
        }
    }

    private ProtoHandshake? IncomingCastHandshake(XiaomiLogical logical)
    {
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _peerType is not (1 or 2) || _lifecycle.IsCancellationRequested ||
            _networking is not { Phase: 3, Auth.Complete: true } || _networking.Closed.IsCancellationRequested ||
            logical.Auth is not { Complete: true } auth || logical.Closed.IsCancellationRequested ||
            auth.PeerFullId != PeerFullId || PeerFullId == _account.FullId || string.IsNullOrWhiteSpace(_deviceName))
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

    private async Task<XiaomiCastSession> OpenCastSessionAsync(CancellationToken token)
    {
        PendingCast? pending;
        Task preparation;
        while (true)
        {
            Task released;
            lock (_channelsGate)
            {
                token.ThrowIfCancellationRequested();
                _lifecycle.Token.ThrowIfCancellationRequested();
                if (_relayCastReleased == null)
                {
                    if (CastInUse) throw new InvalidOperationException("该设备已在投屏。");
                    _openingCast = true;
                    pending = _incomingCast;
                    preparation = _incomingCastTask;
                    break;
                }
                released = _relayCastReleased.Task;
            }
            // 关闭接力后立即投屏时，等临时通道释放，再在锁内重新检查并领取。
            await released.WaitAsync(token);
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
            token.ThrowIfCancellationRequested();
            _lifecycle.Token.ThrowIfCancellationRequested();
            var channel = await OpenMediaAsync(XiaomiLyraProtocol.CastService, XiaomiLyraProtocol.PairTrust, [], token);
            return new XiaomiCastSession(channel, () => _notificationInbox?.Writer);
        }
        finally
        {
            lock (_channelsGate) _openingCast = false;
        }
    }
}
