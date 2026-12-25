// 参考 HyperClix 37d8b46 (MIT) session/actor/command.rs，优先领取手机已建好的 CAST 通道。
using Hyperclix.Proto.Lyra;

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
        internal IXiaomiMediaChannel? Channel { get; set; }
    }

    private bool CastInUse => _openingCast || _logicals.Values.Any(
        logical => logical.Service == XiaomiLyraProtocol.CastService && logical != _incomingCast?.Logical);

    private void TryAcceptIncomingCast(LogicalDecoded frame, LogicalSync sync)
    {
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || sync.Trust != XiaomiLyraProtocol.PairTrust)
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
        var closed = pending.Logical.Closed;
        try
        {
            var channel = await AcceptMediaAsync(pending.Logical, sync, _lifecycle.Token);
            // HyperClix actor/sdk.rs 在媒体关联完成时就开始保活。只有用户领取后才打开桌面。
            using var standby = CancellationTokenSource.CreateLinkedTokenSource(closed);
            var heartbeat = XiaomiCastSession.HeartbeatAsync(channel, standby.Token);
            pending.Ready.TrySetResult();
            var completed = await Task.WhenAny(pending.Claimed.Task, heartbeat);
            await standby.CancelAsync();
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (completed == pending.Claimed.Task && !closed.IsCancellationRequested && !heartbeat.IsFaulted)
                pending.Channel = channel;
            else
                await channel.DisposeAsync();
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

    private async Task<IXiaomiMediaChannel> OpenCastChannelAsync(CancellationToken token)
    {
        PendingCast? pending;
        Task preparation;
        lock (_channelsGate)
        {
            token.ThrowIfCancellationRequested();
            _lifecycle.Token.ThrowIfCancellationRequested();
            if (CastInUse) throw new InvalidOperationException("该设备已在投屏。");
            _openingCast = true;
            pending = _incomingCast;
            preparation = _incomingCastTask;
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
                    if (pending.Channel != null) return pending.Channel;
                }
                catch (TimeoutException)
                {
                    pending.Logical.Complete();
                }
            }
            token.ThrowIfCancellationRequested();
            _lifecycle.Token.ThrowIfCancellationRequested();
            return await OpenMediaAsync(XiaomiLyraProtocol.CastService, XiaomiLyraProtocol.PairTrust, [], token);
        }
        finally
        {
            lock (_channelsGate) _openingCast = false;
        }
    }
}
