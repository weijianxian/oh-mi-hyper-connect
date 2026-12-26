using System.Diagnostics;
using System.Net;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private ScreenListener? _screenListener;

    // 同一轮直连试探可能相隔约 2.2 秒。以处理结束时间为准，重发不延长去重窗口。
    internal readonly record struct CompletedScreenRequest(ulong? SessionId, long Completed)
    {
        internal bool IsDuplicate(ulong? sessionId, long arrived) =>
            SessionId == sessionId && Stopwatch.GetElapsedTime(Completed, arrived) < TimeSpan.FromSeconds(3);
    }

    private sealed class ScreenListener(Func<ScreenInvitation, CancellationToken, Task<bool>> offer, CancellationToken token)
    {
        internal Func<ScreenInvitation, CancellationToken, Task<bool>> Offer { get; } = offer;
        internal CancellationToken Token { get; } = token;
        internal long Started { get; } = Stopwatch.GetTimestamp();
        internal CompletedScreenRequest? LastLanRequest { get; set; }
        internal ScreenRequest? Current { get; set; }
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    // Source 指向发来事件 16 的备用通道。仅已回复 52020 的同网请求可以没有原媒体通道。
    private sealed class ScreenRequest(PendingCast? source, ulong? sessionId, CancellationToken listener)
    {
        internal ScreenInvitation Invitation { get; } = new() { IsConnectionRequest = source == null };
        internal PendingCast? Source { get; } = source;
        internal ulong? SessionId { get; } = sessionId;
        internal CancellationTokenSource Lifetime { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(listener, source?.Closed ?? default);
        internal TaskCompletionSource<bool> Approved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long LastProbe = Stopwatch.GetTimestamp();
    }

    internal async Task ListenForScreenAsync(Func<ScreenInvitation, CancellationToken, Task<bool>> offer,
        CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifecycle.Token);
        var listener = new ScreenListener(offer, lifetime.Token);
        lock (_channelsGate)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (!IsScreenPeer()) throw new NotSupportedException();
            if (_screenListener != null) throw new InvalidOperationException("已在监听手机投屏请求。");
            _screenListener = listener;
        }
        MediaTrace.Log.Packet("CAST listening");
        try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false); }
        finally
        {
            lock (_channelsGate)
                if (_screenListener == listener) _screenListener = null;
            await listener.Work.ConfigureAwait(false);
        }
    }

    private bool CanOfferLanCast()
    {
        var own = _ownDevice;
        // 本机通告的 KCP 地址必须仍是系统为这台手机选择的同网物理网卡地址。
        return own.LanPort is > 0 and <= ushort.MaxValue && own.LanIp.ToStringUtf8() == _localIp.ToString() &&
            !IPAddress.IsLoopback(_endpoint.Address) && _endpoint.Address.GetAddressBytes() is not [192, 168, 49, _] &&
            _localIp.GetAddressBytes() is not [192, 168, 49, _] &&
            _localIp.Equals(XiaomiLyraDiscovery.FindLocalIp(_endpoint.Address));
    }

    // 读包线程只登记邀请。等待窗口确认或领取都不能阻塞同一条 CAST 的读取、心跳和通知。
    private void OfferScreen(PendingCast? source, IXiaomiMediaChannel? channel, ulong? sessionId, long arrived)
    {
        lock (_channelsGate)
        {
            if (_screenListener is not { } listener || listener.Token.IsCancellationRequested ||
                arrived < listener.Started || !IsScreenPeer() || CastInUse || source != _incomingCast) return;
            if (source != null && (source.Closed.IsCancellationRequested || !IsAuthenticatedCast(source.Logical))) return;
            // 直连按当前监听去重，事件 16 只在原通道内按会话号去重（含缺省的 0）。
            var last = source == null ? listener.LastLanRequest : source.LastRequest;
            if (last?.IsDuplicate(sessionId, arrived) == true) return;

            var previous = listener.Work;
            if (listener.Current is { } current)
            {
                if (current.Source != null) return;
                if (source == null)
                {
                    Volatile.Write(ref current.LastProbe, Stopwatch.GetTimestamp());
                    return;
                }
                // 手机自行改走普通 WLAN 时，原通道上的明确请求优先。
                current.Lifetime.CancelAsync();
            }
            var request = listener.Current = new ScreenRequest(source, sessionId, listener.Token);
            request.Lifetime.CancelAfter(TimeSpan.FromSeconds(15));
            listener.Work = Task.Run(() => ConfirmScreenAsync(listener, request, channel, previous));
        }
    }

    private static TimeSpan ProbeDelay(ScreenRequest request, long started)
    {
        var remaining = TimeSpan.FromMilliseconds(450) - Stopwatch.GetElapsedTime(Volatile.Read(ref request.LastProbe));
        var budget = TimeSpan.FromSeconds(4) - Stopwatch.GetElapsedTime(started);
        return remaining < budget ? remaining : budget;
    }

    private async Task ConfirmScreenAsync(ScreenListener listener, ScreenRequest request,
        IXiaomiMediaChannel? channel, Task previous)
    {
        using var lifetime = request.Lifetime;
        var token = lifetime.Token;
        try
        {
            await previous.ConfigureAwait(false);
            if (request.Source == null)
            {
                // 手机会连续试探直连。留出 450 毫秒供它自行回落，整轮最多等 4 秒。
                var started = Stopwatch.GetTimestamp();
                TimeSpan remaining;
                while ((remaining = ProbeDelay(request, started)) >= TimeSpan.FromMilliseconds(1))
                    await Task.Delay(remaining, token).ConfigureAwait(false);
                if (!CanOfferLanCast()) return;
            }
            token.ThrowIfCancellationRequested();
            MediaTrace.Log.Packet($"CAST invitation fallback={request.Source == null}");
            if (await listener.Offer(request.Invitation, token).ConfigureAwait(false) && !token.IsCancellationRequested)
            {
                request.Approved.TrySetResult(true);
                await request.Claimed.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { MediaTrace.Log.Packet($"CAST invitation error={error.GetType().Name}"); }
        finally
        {
            lock (_channelsGate)
            {
                if (listener.Current == request)
                {
                    listener.Current = null;
                    var completed = new CompletedScreenRequest(request.SessionId, Stopwatch.GetTimestamp());
                    if (request.Source is { } source) source.LastRequest = completed;
                    else listener.LastLanRequest = completed;
                }
            }
            request.Approved.TrySetResult(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        if (request.Claimed.Task.IsCompleted || request.Source?.Closed.IsCancellationRequested == true) return;
        MediaTrace.Log.Packet("CAST invitation declined");
        if (channel == null || request.SessionId is not { } id) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await channel.SendAsync(XiaomiCastProtocol.PrepareResponse(id, false), timeout.Token, waitForAck: false); }
        catch (Exception) { /* 手机可在提示关闭的同时撤回通道。 */ }
    }

    private static ScreenConnectionException ExpiredInvitation() =>
        new("手机投屏邀请已失效，请在手机上重新发起。", new InvalidOperationException());

    private async Task<ScreenRequest> WaitForScreenApprovalAsync(ScreenInvitation invitation, CancellationToken token)
    {
        ScreenRequest request;
        lock (_channelsGate)
        {
            if (_screenListener?.Current is not { } current || current.Invitation != invitation)
                throw ExpiredInvitation();
            request = current;
        }
        // 窗口初始化会在用户确认回调返回前启动播放，这里只等确认结果。
        if (!await request.Approved.Task.WaitAsync(token)) throw ExpiredInvitation();
        return request;
    }

    // 与取得 _openingCast 在同一把锁内执行，旧邀请不能跨通道、跨连接或重复使用。
    private Task? ClaimScreenOrWait(ScreenRequest request, long started, CancellationToken token)
    {
        if (_screenListener?.Current != request || request.Lifetime.IsCancellationRequested || !IsScreenPeer())
            throw ExpiredInvitation();
        if (request.Source == null)
        {
            // 弹窗期间可能刚收到下一条 SYNC。只有同一连接再次完成 52020 才能沿用本次确认。
            if (_incomingCast is { } probe)
                return WaitForDirectProbeAsync(probe.Ready.Task, request.Lifetime.Token, token);
            var remaining = ProbeDelay(request, started);
            if (remaining >= TimeSpan.FromMilliseconds(1)) return Task.Delay(remaining, token);
        }
        if (_incomingCast != request.Source ||
            request.Source is { } source && (source.Closed.IsCancellationRequested || !IsAuthenticatedCast(source.Logical)) ||
            !request.Claimed.TrySetResult()) throw ExpiredInvitation();
        return null;
    }

    internal static async Task WaitForDirectProbeAsync(Task<CastPreparation> preparation,
        CancellationToken withdrawn, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(withdrawn, token);
        try
        {
            if (await preparation.WaitAsync(stop.Token).ConfigureAwait(false) != CastPreparation.DirectRejected)
                throw ExpiredInvitation();
        }
        catch (OperationCanceledException) when (withdrawn.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw ExpiredInvitation();
        }
    }
}
