using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private CancellationTokenSource? _localRingListener;
    private Task<string?> _localRingTask = Task.FromResult<string?>(null);
    private LocalRingPlayback? _localRing;
    private long _lastLocalRingStart;

    public Task<string?> StartLocalRingListenerAsync(ILocalRingAudio audio, IProgress<LocalRingState> progress)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(progress);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (transport is not ILocalRingTransport source)
                return Task.FromResult<string?>("当前连接不支持查找这台电脑。");
            if (_localRingListener != null && !_localRingTask.IsCompleted) return _localRingTask;
            _localRingListener?.Dispose();
            _localRingListener = new CancellationTokenSource();
            return _localRingTask = ListenForLocalRingAsync(source, audio, progress, _localRingListener, _localRingTask);
        }
    }

    // 手动停止只结束这一次响铃，下一条新的查找请求仍可到达。
    public void StopLocalRing()
    {
        lock (_gate) _localRing?.Stop(LocalRingState.StoppedByUser);
    }

    public void StopLocalRingListener()
    {
        lock (_gate)
        {
            if (_localRingListener == null) return;
            _localRing?.Stop(LocalRingState.Interrupted);
            _localRingTask = CancelAsync(_localRingListener, _localRingTask);
            _localRingListener = null;
        }
    }

    private async Task<string?> ListenForLocalRingAsync(ILocalRingTransport source, ILocalRingAudio audio,
        IProgress<LocalRingState> progress, CancellationTokenSource listener, Task previous)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var token = listener.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            await source.ListenForLocalRingAsync(device, () => progress.Report(LocalRingState.Listening),
                (channel, closed) => ServeLocalRingAsync(channel, audio, progress, listener, closed), token)
                .ConfigureAwait(false);
            return token.IsCancellationRequested ? null : "查找服务已断开，请刷新设备。";
        }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
        catch (NotSupportedException) { return "手机未提供查找服务，请检查互联互通设置。"; }
        catch (TransferDeviceUnavailableException error) { return error.Message; }
        catch (TimeoutException) { return "连接查找服务超时，请刷新设备。"; }
        catch (Exception) { return "与手机的查找连接已断开，请刷新设备。"; }
    }

    private async Task ServeLocalRingAsync(ILocalRingChannel channel, ILocalRingAudio audio,
        IProgress<LocalRingState> progress, CancellationTokenSource listener, CancellationToken closed)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(listener.Token, closed);
        var token = connection.Token;
        LocalRingPlayback? playback = null;
        Task<LocalRingRequest>? pending = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                pending ??= channel.ReceiveAsync(token);
                if (playback != null)
                {
                    // 手动停止和超时不打断正在进行的读取，同一条通道始终只有一个读取者。
                    await Task.WhenAny(playback.Ended, pending).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (playback.Ended.IsCompleted)
                    {
                        var ended = await FinishAsync().ConfigureAwait(false);
                        await channel.ReplyAsync(null, ended, token).ConfigureAwait(false);
                        continue;
                    }
                }

                var request = await pending.ConfigureAwait(false);
                pending = null;
                token.ThrowIfCancellationRequested();
                var state = playback == null ? LocalRingState.Listening : LocalRingState.Ringing;
                switch (request.Command)
                {
                    case LocalRingCommand.Start:
                        lock (_gate)
                        {
                            if (listener != _localRingListener || token.IsCancellationRequested) return;
                            // 已停止、已超时或正在响铃的同一请求只回报现状，不能重放或续时。
                            if (request.Timestamp <= _lastLocalRingStart) break;
                            _lastLocalRingStart = request.Timestamp;
                            if (playback != null) break;
                            playback = _localRing = LocalRingPlayback.TryStart(audio, token);
                            state = playback == null ? LocalRingState.AudioFailed : LocalRingState.Ringing;
                        }
                        progress.Report(state);
                        break;
                    case LocalRingCommand.Stop:
                    case LocalRingCommand.StopService:
                        if (playback != null)
                        {
                            playback.Stop(LocalRingState.StoppedByPhone);
                            state = await FinishAsync().ConfigureAwait(false);
                        }
                        if (request.Command == LocalRingCommand.StopService) continue;
                        break;
                    case LocalRingCommand.GetStatus:
                        break;
                    default:
                        continue;
                }
                await channel.ReplyAsync(request.Command, state, token).ConfigureAwait(false);
            }
        }
        finally
        {
            await connection.CancelAsync().ConfigureAwait(false);
            if (playback != null) await FinishAsync().ConfigureAwait(false);
            if (pending != null) await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<LocalRingState> FinishAsync()
        {
            var state = await playback!.Ended.ConfigureAwait(false);
            lock (_gate)
                if (_localRing == playback) _localRing = null;
            playback = null;
            progress.Report(state);
            return state;
        }
    }

    // 声音寿命独立于网络读写。即使回执堵塞，断线、用户停止和 30 秒上限也会释放句柄。
    private sealed class LocalRingPlayback
    {
        private readonly TaskCompletionSource<LocalRingState> _stop =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private LocalRingPlayback(IDisposable sound, CancellationToken closed) => Ended = PlayAsync(sound, closed);
        internal Task<LocalRingState> Ended { get; }
        internal void Stop(LocalRingState reason) => _stop.TrySetResult(reason);

        internal static LocalRingPlayback? TryStart(ILocalRingAudio audio, CancellationToken closed)
        {
            try { return audio.TryStart() is { } sound ? new LocalRingPlayback(sound, closed) : null; }
            catch (Exception) { return null; }
        }

        private async Task<LocalRingState> PlayAsync(IDisposable sound, CancellationToken closed)
        {
            try
            {
                using (sound)
                    return await _stop.Task.WaitAsync(TimeSpan.FromSeconds(30), closed).ConfigureAwait(false);
            }
            catch (TimeoutException) { return LocalRingState.TimedOut; }
            catch (OperationCanceledException) { return LocalRingState.Interrupted; }
            catch (Exception) { return LocalRingState.AudioFailed; }
        }
    }
}
