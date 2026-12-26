// 参考 HyperClix 37d8b46 (MIT) features/desktop/{screen,audio}.rs 和 session/actor/sdk.rs。
// 备用与活跃状态共享同一条 CAST 控制通道、读取任务和跨包帧缓冲。
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiCastSession(IXiaomiMediaChannel channel,
    Func<ChannelWriter<XiaomiNotifications.Packet>?>? notifications = null,
    Func<ProtoHandshake?>? handshakeReply = null,
    Action<ulong, long>? prepareScreen = null) : IAsyncDisposable
{
    private readonly XiaomiCastProtocol _protocol = new(channel, notifications, handshakeReply, prepareScreen);
    private readonly CancellationTokenSource _reading = new();
    private Task<IMessage>? _standbyRead;
    private ChannelReader<ScreenInput>? _input;
    private ChannelWriter<ScreenAudioFocus>? _focusUpdates;
    private int _desktopVersion;
    private AudioFocusMsg? _mediaFocus;
    private ulong _sessionId;
    private uint _mirrorPort;
    private ScreenInput.Pointer? _pressed;
    private bool? _landscape;
    private int _beforeResize;

    private bool IsAssigned => _mirrorPort != 0;

    internal Task ListenAsync() => _standbyRead ??= _protocol.ListenAsync(_reading.Token);

    internal async Task RunAsync(Func<int, CancellationToken, Task> receive, CancellationToken cancellationToken,
        ChannelReader<ScreenInput>? input = null, ulong? prepareSession = null, bool lanFallback = false)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = active.Token;
        _input = input;
        if (_standbyRead != null) await _protocol.ClaimAsync(_standbyRead, token);
        if (prepareSession is { } original)
        {
            await channel.SendAsync(XiaomiCastProtocol.PrepareResponse(original, true), token);
            MediaTrace.Log.Packet("CAST -> prepare accepted=True");
        }
        // 手机发起时原样确认其会话；未给出编号或由本机反向建链时为 OPEN 分配新编号。
        var session = prepareSession ?? 0;
        if (session == 0 && (prepareSession.HasValue || lanFallback))
            session = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await channel.SendAsync(XiaomiCastProtocol.Open(session), token);
        MediaTrace.Log.Packet($"CAST -> OPEN_SCREEN standby={_standbyRead != null} fallback={lanFallback}");
        // 控制请求发出后才开始计算手机端确认时间。
        active.CancelAfter(TimeSpan.FromSeconds(12));

        // 本机停止后仍需在同一个读取任务上等手机确认关闭，保留已读的半个帧。
        var reading = _reading;
        Task<IMessage>? update = _standbyRead;
        _standbyRead = null;
        Task<bool>? inputReady = null;
        var heartbeat = HeartbeatAsync(channel, token);
        Task? video = null;
        try
        {
            while (true)
            {
                // 等待输入时保留唯一的读包任务。桌面更新优先，按键对与尺寸确认串行发送。
                update ??= _protocol.ReadControlAsync(reading.Token);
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
                    else
                    {
                        inputReady = null;
                        await ReleasePointerAsync(token);
                    }
                    continue;
                }
                if (completed != update)
                {
                    await completed;
                    return;
                }

                var message = await update;
                update = null;
                if (message is AudioFocusMsg focus)
                {
                    token.ThrowIfCancellationRequested();
                    ApplyAudioFocus(focus);
                    continue;
                }
                var change = AcceptDesktopUpdate(message);
                if (change == null)
                {
                    token.ThrowIfCancellationRequested();
                    continue;
                }
                if (change.Configuration == 3)
                {
                    if (!IsAssigned)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new ScreenConnectionException("手机在连接建立前结束了投屏，请重试并留意手机上的确认提示。",
                            new InvalidOperationException("分配桌面端口前收到 ON_HIDE。"));
                    }
                    _mirrorPort = 0;
                    return;
                }
                // 屏幕数量上限只影响创建请求，已分配的桌面由 ON_HIDE 结束。
                if (!IsAssigned && change.Configuration == 7) throw new ScreenLimitException();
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
            _input = null;
            _focusUpdates?.TryComplete();
            _focusUpdates = null;
            _mediaFocus = null;
            await active.CancelAsync();
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (IsAssigned) await TryCloseAsync(update, reading);
            _pressed = null;
            await reading.CancelAsync();
            if (update != null) await ((Task)update).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (video != null) await video.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private ScreenUpdate? AcceptDesktopUpdate(IMessage message, ulong? closingSessionId = null)
    {
        if (message is UpdateMirrorPort port)
        {
            MediaTrace.Log.Packet($"CAST <- type=55 port={port.Port} assigned={IsAssigned}");
            // 类型 55 只补齐首次分配，不能接管已有桌面或改写输入、焦点的会话。
            if (IsAssigned || (_sessionId != 0 && port.SessionId != _sessionId)) return null;
            return new ScreenUpdate { SessionId = port.SessionId, Port = port.Port };
        }
        if (message is not ScreenUpdate change) return null;
        MediaTrace.Log.Packet($"CAST <- type=5 config={change.Configuration} size={change.Width}x{change.Height} port={change.Port} assigned={IsAssigned}");
        if (!IsAssigned) return change;
        // 类型 5 和 55 分配的端口都绑定当前视频流。后续更新可省略端口和会话，尺寸变化可切换会话。
        if (change.Port != 0 && change.Port != _mirrorPort) return null;
        // 关闭期间尺寸确认可切换会话，ON_HIDE 仍可应答原 CLOSE_SCREEN。
        if (change.Configuration == 3 && change.SessionId == closingSessionId) return change;
        if (_sessionId != 0 && change.SessionId != 0 && change.SessionId != _sessionId && change.Configuration != 1)
            return null;
        return change;
    }

    private async Task ApplyUpdateAsync(ScreenUpdate change, CancellationToken token)
    {
        if (change.Port > ushort.MaxValue)
            throw new InvalidDataException("手机返回的投屏端口无效。");
        var newSession = change.SessionId != 0 && change.SessionId != _sessionId;
        bool? landscape = null;
        if (change.HasLandscape) landscape = change.Landscape;
        else if (change.Width > 0 && change.Height > 0) landscape = change.Width > change.Height;
        var previousLandscape = _landscape ?? _pressed?.Landscape;
        var rotated = landscape.HasValue && previousLandscape.HasValue && landscape != previousLandscape;
        if (newSession || change.Configuration == 1 || rotated)
        {
            if (IsAssigned)
            {
                // 先在原桌面结束拖动。记录队列边界，切换前的指针坐标只对旧画面有效。
                _beforeResize = _input is { CanCount: true } ? _input.Count : 0;
                await ReleasePointerAsync(token);
            }
            _landscape = null;
        }
        if (landscape.HasValue) _landscape = landscape;
        if (newSession)
        {
            if (IsAssigned)
            {
                // 同一 CAST 通道更换了桌面。每个后续快照都带上版本，避免队列合并时漏掉切换。
                _desktopVersion++;
                _mediaFocus = null;
                PublishAudioFocus();
            }
            _sessionId = change.SessionId;
        }
        if (change.Port != 0) _mirrorPort = change.Port;
        if (IsAssigned && _mediaFocus is { HasSessionId: true } early && early.SessionId != _sessionId)
            _mediaFocus = null;
        token.ThrowIfCancellationRequested();
        if (change.Configuration == 1)
            await channel.SendAsync(XiaomiCastProtocol.Acknowledge(_sessionId), token);
        if (newSession && _focusUpdates != null)
            await TrySyncAudioFocusAsync(token);
    }

    private void ApplyAudioFocus(AudioFocusMsg focus)
    {
        // 主桌面从打开请求起即为屏幕 0。早于端口的焦点只保留一条，待桌面分配后核对会话。
        if ((IsAssigned || _sessionId != 0) && focus.HasSessionId && focus.SessionId != _sessionId) return;
        bool changed = _mediaFocus?.Muted != focus.Muted;
        _mediaFocus = focus;
        if (changed) PublishAudioFocus();
    }

    // 手机没有报告过静音时，仅由本机的音量决定是否播放。旧设备无需应答查询即可手动调音。
    private void PublishAudioFocus() =>
        _focusUpdates?.TryWrite(new ScreenAudioFocus(_desktopVersion, _mediaFocus?.Muted == true));

    private async Task TrySyncAudioFocusAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await channel.SendAsync(XiaomiCastProtocol.SyncAudioFocus(_sessionId), timeout.Token, waitForAck: false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // 同步仅用于刷新状态。保留上次手机要求，继续接收主动推送和视频。
        }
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
            case ScreenInput.SyncAudioFocus sync:
                if (_focusUpdates != sync.Updates)
                {
                    _focusUpdates?.TryComplete();
                    _focusUpdates = sync.Updates;
                    PublishAudioFocus();
                }
                await TrySyncAudioFocusAsync(token);
                break;
            case ScreenInput.Key key:
                try
                {
                    await channel.SendAsync(XiaomiCastProtocol.Key(_sessionId, key.Code, true, key.Modifiers),
                        token, waitForAck: false);
                }
                finally
                {
                    // 取消可能发生在按下已入队、发送方法尚未返回时。仍需独立尝试抬起电源等按键。
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await channel.SendAsync(XiaomiCastProtocol.Key(_sessionId, key.Code, false, key.Modifiers),
                        release.Token, waitForAck: false);
                }
                break;
            case ScreenInput.Text text:
                await channel.SendAsync(XiaomiCastProtocol.Text(_sessionId, text.Value), token, waitForAck: false);
                break;
            case ScreenInput.Pointer pointer:
                await SendPointerAsync(pointer, commands, token);
                break;
        }
    }

    private async Task SendPointerAsync(ScreenInput.Pointer pointer, ChannelReader<ScreenInput> commands,
        CancellationToken token)
    {
        if (_landscape.HasValue && pointer.Landscape.HasValue && pointer.Landscape != _landscape) return;
        if (pointer.Action == ScreenPointerAction.Press)
        {
            if (_pressed != null) await ReleasePointerAsync(token);
            _pressed = pointer;
        }
        else if (pointer.Action is ScreenPointerAction.Drag or ScreenPointerAction.Release)
        {
            if (_pressed?.Button != pointer.Button) return;
            // 只合并同一画面、同一按键的连续拖动，抬起始终采用自己的坐标。
            while (pointer.Action == ScreenPointerAction.Drag && commands.TryPeek(out var next) &&
                   next is ScreenInput.Pointer { Action: ScreenPointerAction.Drag } move &&
                   move.Button == pointer.Button && move.Landscape == pointer.Landscape && commands.TryRead(out _))
                pointer = move;
            _pressed = pointer;
        }
        await channel.SendAsync(XiaomiCastProtocol.Pointer(_sessionId, pointer.Action, pointer.Position, pointer.Button),
            token, waitForAck: false);
        if (pointer.Action == ScreenPointerAction.Release) _pressed = null;
    }

    private async Task ReleasePointerAsync(CancellationToken token)
    {
        if (_pressed is not { } pointer) return;
        var release = XiaomiCastProtocol.Pointer(_sessionId, ScreenPointerAction.Release, pointer.Position, pointer.Button);
        await channel.SendAsync(release, token, waitForAck: false);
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

    private async Task TryCloseAsync(Task<IMessage>? update, CancellationTokenSource reading)
    {
        reading.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (update is { IsCompletedSuccessfully: true } && AcceptDesktopUpdate(update.Result) is { Configuration: 3 })
                return;
            await ReleasePointerAsync(reading.Token);
            var closingSessionId = _sessionId;
            await channel.SendAsync(XiaomiCastProtocol.Close(closingSessionId), reading.Token);
            // CLOSE_SCREEN 是异步请求。手机在 ON_HIDE 前仍可能要求确认尺寸变化。
            while (true)
            {
                var message = update == null ? await _protocol.ReadDesktopAsync(reading.Token) : await update;
                update = null;
                if (AcceptDesktopUpdate(message, closingSessionId) is not { } change) continue;
                if (change.Configuration == 3) return;
                await ApplyUpdateAsync(change, reading.Token);
            }
        }
        catch (Exception)
        {
            // 对端也可能先关闭服务。清理失败不覆盖原始断开原因。
        }
    }
}
