// 参考 HyperClix 37d8b46 (MIT) features/desktop/screen.rs 和 session/actor/sdk.rs。
// 备用与活跃状态共享同一条 CAST 控制通道、读取任务和跨包帧缓冲。
using System.Threading.Channels;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiCastSession(IXiaomiMediaChannel channel,
    Func<ChannelWriter<XiaomiNotifications.Packet>?>? notifications = null,
    Func<ProtoHandshake?>? handshakeReply = null) : IAsyncDisposable
{
    private readonly XiaomiCastProtocol _protocol = new(channel, notifications, handshakeReply);
    private readonly CancellationTokenSource _reading = new();
    private Task<ScreenUpdate>? _standbyRead;
    private ChannelReader<ScreenInput>? _input;
    private ulong _sessionId;
    private bool _assigned;
    private ScreenPoint? _pressed;
    private bool? _landscape;
    private int _beforeResize;

    internal Task ListenAsync()
    {
        _protocol.Standby = true;
        return _standbyRead ??= _protocol.ReadDesktopAsync(_reading.Token);
    }

    internal async Task RunAsync(Func<int, CancellationToken, Task> receive, CancellationToken cancellationToken,
        ChannelReader<ScreenInput>? input = null)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = active.Token;
        _input = input;
        _protocol.Standby = false;
        await channel.SendAsync(XiaomiCastProtocol.Open(), token);
        // 控制请求发出后才开始计算手机端确认时间。
        active.CancelAfter(TimeSpan.FromSeconds(12));

        // 本机停止后仍需在同一个读取任务上等手机确认关闭，保留已读的半个帧。
        var reading = _reading;
        Task<ScreenUpdate>? update = _standbyRead;
        _standbyRead = null;
        Task<bool>? inputReady = null;
        var heartbeat = HeartbeatAsync(channel, token);
        Task? video = null;
        try
        {
            while (true)
            {
                // 等待输入时保留唯一的读包任务。桌面更新优先，按键对与尺寸确认串行发送。
                update ??= _protocol.ReadDesktopAsync(reading.Token);
                Task completed;
                if (video == null) completed = await Task.WhenAny(update, heartbeat);
                else if (inputReady == null) completed = await Task.WhenAny(update, heartbeat, video);
                else completed = await Task.WhenAny(update, heartbeat, video, inputReady);
                if (completed == inputReady && input != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (await inputReady)
                    {
                        await SendNextInputAsync(input, token);
                        inputReady = input.WaitToReadAsync(token).AsTask();
                    }
                    else inputReady = null;
                    continue;
                }
                if (completed != update)
                {
                    await completed;
                    return;
                }

                var change = await update;
                update = null;
                if (change.Configuration == 3)
                {
                    if (!_assigned)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new ScreenConnectionException("手机在连接建立前结束了投屏，请重试并留意手机上的确认提示。",
                            new InvalidOperationException("分配桌面端口前收到 ON_HIDE。"));
                    }
                    _assigned = false;
                    return;
                }
                // 屏幕数量上限只影响创建请求，已分配的桌面由 ON_HIDE 结束。
                if (!_assigned && change.Configuration == 7) throw new ScreenLimitException();
                await ApplyUpdateAsync(change, token);
                if (video == null && change.Port != 0)
                {
                    active.CancelAfter(Timeout.InfiniteTimeSpan);
                    video = receive((int)change.Port, token);
                    inputReady = input?.WaitToReadAsync(token).AsTask();
                }
            }
        }
        catch (OperationCanceledException error) when (active.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("等待手机确认投屏超时。", error);
        }
        finally
        {
            await active.CancelAsync();
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (_assigned) await TryCloseAsync(update, reading);
            await reading.CancelAsync();
            if (update != null) await ((Task)update).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (video != null) await video.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ApplyUpdateAsync(ScreenUpdate change, CancellationToken token)
    {
        if (change.Port > ushort.MaxValue)
            throw new InvalidDataException("手机返回的投屏端口无效。");
        var newSession = change.SessionId != 0 && change.SessionId != _sessionId;
        if (newSession || change.Configuration == 1)
        {
            if (_assigned)
            {
                // 先在原桌面结束拖动。记录队列边界，切换前的指针坐标只对旧画面有效。
                _beforeResize = _input is { CanCount: true } ? _input.Count : 0;
                await ReleasePointerAsync(token);
            }
            _landscape = null;
        }
        if (change.HasLandscape) _landscape = change.Landscape;
        else if (change.Width > 0 && change.Height > 0) _landscape = change.Width > change.Height;
        if (newSession) _sessionId = change.SessionId;
        if (change.Port != 0) _assigned = true;
        token.ThrowIfCancellationRequested();
        if (change.Configuration == 1)
            await channel.SendAsync(XiaomiCastProtocol.Acknowledge(_sessionId), token);
    }

    private async Task SendNextInputAsync(ChannelReader<ScreenInput> commands, CancellationToken token)
    {
        if (!commands.TryRead(out var inputEvent)) return;
        if (_beforeResize > 0)
        {
            _beforeResize--;
            if (inputEvent is ScreenInput.Pointer) return;
        }
        switch (inputEvent)
        {
            case ScreenInput.Key key:
                try
                {
                    await channel.SendAsync(XiaomiCastProtocol.Key(_sessionId, key.Code, true), token, waitForAck: false);
                }
                finally
                {
                    // 取消可能发生在按下已入队、发送方法尚未返回时。仍需独立尝试抬起电源等按键。
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await channel.SendAsync(XiaomiCastProtocol.Key(_sessionId, key.Code, false), release.Token,
                        waitForAck: false);
                }
                break;
            case ScreenInput.Text text:
                await channel.SendAsync(XiaomiCastProtocol.Text(_sessionId, text.Value), token, waitForAck: false);
                break;
            case ScreenInput.Pointer(var action, var position, var landscape):
                if (_landscape.HasValue && landscape.HasValue && landscape != _landscape) return;
                if (action is ScreenPointerAction.Drag or ScreenPointerAction.Release && _pressed == null) return;
                // 保留相邻移动的最新位置，按下、抬起和按键仍按原顺序发送。
                while (action == ScreenPointerAction.Drag && commands.TryPeek(out var next) &&
                       next is ScreenInput.Pointer { Action: ScreenPointerAction.Drag } move &&
                       move.Landscape == landscape && commands.TryRead(out _))
                    position = move.Position;
                if (action is ScreenPointerAction.Press or ScreenPointerAction.Drag) _pressed = position;
                await channel.SendAsync(XiaomiCastProtocol.Pointer(_sessionId, action, position), token, waitForAck: false);
                if (action == ScreenPointerAction.Release) _pressed = null;
                break;
        }
    }

    private async Task ReleasePointerAsync(CancellationToken token)
    {
        if (_pressed is not { } point) return;
        await channel.SendAsync(XiaomiCastProtocol.Pointer(_sessionId, ScreenPointerAction.Release, point),
            token, waitForAck: false);
        _pressed = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _reading.CancelAsync();
        if (_standbyRead != null) await ((Task)_standbyRead).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _reading.Dispose();
        await channel.DisposeAsync();
    }

    internal static async Task HeartbeatAsync(IXiaomiMediaChannel channel, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var heartbeat = new byte[5];
        while (await timer.WaitForNextTickAsync(token))
            await channel.SendAsync(heartbeat, token);
    }

    private async Task TryCloseAsync(Task<ScreenUpdate>? update, CancellationTokenSource reading)
    {
        reading.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (update is { IsCompletedSuccessfully: true } && update.Result.Configuration == 3) return;
            await ReleasePointerAsync(reading.Token);
            await channel.SendAsync(XiaomiCastProtocol.Close(_sessionId), reading.Token);
            // CLOSE_SCREEN 是异步请求。手机在 ON_HIDE 前仍可能要求确认尺寸变化。
            while (true)
            {
                var change = await (update ?? _protocol.ReadDesktopAsync(reading.Token));
                if (change.Configuration == 3) return;
                await ApplyUpdateAsync(change, reading.Token);
                update = null;
            }
        }
        catch (Exception)
        {
            // 对端也可能先关闭服务。清理失败不覆盖原始断开原因。
        }
    }
}
