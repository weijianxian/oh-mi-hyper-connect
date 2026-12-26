namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private Task<DeviceRingResult>? _ringWork;
    private CancellationTokenSource? _ringStop;
    private Task _ringStopCallbacks = Task.CompletedTask;

    public Task<DeviceRingResult> SetRingAsync(bool start, IProgress<DeviceRingProgress> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (transport is not IDeviceRingTransport ring)
                return Task.FromResult(DeviceRingResult.Unsupported);

            // 开始和随后的停止共用同一个通道。只有本次操作已结束时才单独下发停止。
            if (_ringWork is { IsCompleted: false } active)
            {
                if (!start && _ringStop is { IsCancellationRequested: false } stop)
                    _ringStopCallbacks = stop.CancelAsync();
                return active;
            }

            var signal = start ? new CancellationTokenSource() : null;
            _ringStop = signal;
            _ringStopCallbacks = Task.CompletedTask;
            var command = new DeviceRingCommand(start, progress, signal?.Token ?? CancellationToken.None);
            return _ringWork = RunAsync();

            async Task<DeviceRingResult> RunAsync()
            {
                try
                {
                    // 电量与响铃使用相同的 shared_channel，复用其排队和会话退出等待。
                    return await QueueQuery((target, token) => ring.SetRingAsync(target, command, token),
                        ref _powerQueryFinished, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _ringStop = null;
                    using (signal)
                        await _ringStopCallbacks.ConfigureAwait(false);
                }
            }
        }
    }
}
