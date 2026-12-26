namespace OhMyHyperConnect.Core.Transfers;

public sealed partial class TransferSession
{
    private bool _started;
    private long _pauseVersion;
    private Task? _pauseTask;

    /// <summary>暂停请求一经接受即撤下所有在线目标，旧连接释放完毕后才允许恢复。</summary>
    public bool IsPaused { get { lock (_gate) return _pauseTask != null; } }

    public Task PauseAsync()
    {
        Task stopping;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            // 连续暂停也要撤销正在等待旧连接退出的恢复请求。
            _pauseVersion++;
            if (_pauseTask != null) return _pauseTask;
            stopping = _pauseTask = StopNetworkAsync();
        }
        Changed?.Invoke();
        return stopping;
    }

    public async Task ResumeAsync()
    {
        Task stopping;
        long version;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            if (_pauseTask == null) return;
            stopping = _pauseTask;
            version = _pauseVersion;
        }

        await stopping.ConfigureAwait(false);
        lock (_gate)
        {
            if (_stopping != null || _pauseTask == null || version != _pauseVersion) return;
            _refresh.Wait(0); // 丢弃上一轮尚未消费的手动刷新。
            _lifetime = new CancellationTokenSource();
            _pauseTask = null;
            if (_started) StartDiscovery();
        }
        Changed?.Invoke();
    }

    // 在 _gate 内撤下整轮网络任务。清理历史可以并行进行，等待范围独立于可见记录。
    private async Task StopNetworkAsync()
    {
        using var lifetime = _lifetime;
        var cancellation = lifetime.CancelAsync();
        var discovery = _discovery ?? Task.CompletedTask;
        var receivers = _receivers.Values.ToArray();
        var sends = Task.WhenAll(_sends);
        _discovery = null;
        _discoveryPending = false;
        _discoveryError = null;
        _devices = [];
        _receivers.Clear();
        _sends.Clear();

        // 等父令牌完成取消传播，再释放各监听器。某一项失败也要等待其余任务退出。
        await cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var listeners = Task.WhenAll(receivers.Select(receiver => receiver.StopAsync()));
        await Task.WhenAll(cancellation, discovery, listeners, sends).ConfigureAwait(false);
    }
}
