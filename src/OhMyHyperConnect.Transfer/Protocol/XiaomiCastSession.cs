// 参考 HyperClix 37d8b46 (MIT) features/desktop/screen.rs 和 session/actor/sdk.rs。
// 仅管理桌面屏幕。控制通道由调用方持有，画面流与心跳随本次投屏退出。
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiCastSession(IXiaomiMediaChannel channel)
{
    private readonly XiaomiCastProtocol _protocol = new(channel);
    private ulong _sessionId;
    private bool _assigned;

    internal async Task RunAsync(Func<int, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = active.Token;
        await channel.SendAsync(XiaomiCastProtocol.Open(), token);
        // 控制请求发出后才开始计算手机端确认时间。
        active.CancelAfter(TimeSpan.FromSeconds(12));

        // 本机停止后仍需在同一个读取任务上等手机确认关闭，保留已读的半个帧。
        using var reading = new CancellationTokenSource();
        Task<ScreenUpdate>? update = null;
        var heartbeat = HeartbeatAsync(channel, token);
        Task? video = null;
        try
        {
            while (true)
            {
                update = _protocol.ReadDesktopAsync(reading.Token);
                var completed = video == null
                    ? await Task.WhenAny(update, heartbeat)
                    : await Task.WhenAny(update, heartbeat, video);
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
        if (change.SessionId != 0) _sessionId = change.SessionId;
        if (change.Port != 0) _assigned = true;
        token.ThrowIfCancellationRequested();
        if (change.Configuration == 1)
            await channel.SendAsync(XiaomiCastProtocol.Acknowledge(_sessionId), token);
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
