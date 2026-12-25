using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("OhMyHyperConnect.Tests")]

namespace OhMyHyperConnect.Core.Transfers;

/// <summary>管理一次登录期间的设备发现、接收监听及收发记录。</summary>
public sealed class TransferSession : IAsyncDisposable
{
    private readonly ITransferTransport _transport;
    private readonly Func<TransferSnapshot, CancellationToken, Task<bool>> _confirm;
    private string _destination;
    private bool _autoReceive;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly Dictionary<string, Receiver> _receivers = new(StringComparer.Ordinal);
    private readonly List<Transfer> _transfers = [];
    private readonly List<Task> _sends = [];
    private readonly StringComparer _byName = StringComparer.Create(
        CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    private Task? _discovery;
    private Task? _stopping;
    private bool _discoveryPending;
    private IReadOnlyList<TransferDevice> _devices = [];
    private string? _discoveryError;

    public TransferSession(ITransferTransport transport, string destination,
        Func<TransferSnapshot, CancellationToken, Task<bool>> confirm)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
        _destination = destination;
    }

    internal TimeSpan ConfirmationTimeout { get; init; } = TimeSpan.FromSeconds(45);
    internal TimeSpan DiscoveryInterval { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public string Destination
    {
        get { lock (_gate) return _destination; }
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            lock (_gate) _destination = value;
        }
    }

    public bool AutoReceive
    {
        get { lock (_gate) return _autoReceive; }
        set { lock (_gate) _autoReceive = value; }
    }

    public IReadOnlyList<TransferDevice> Devices { get { lock (_gate) return _devices; } }
    public bool IsAuthenticating
    {
        get
        {
            lock (_gate)
                return _discoveryPending || _receivers.Values.Any(receiver =>
                    receiver.AuthenticatedDevice is null && receiver.Retry is null);
        }
    }

    public string? DiscoveryError
    {
        get
        {
            lock (_gate)
            {
                if (_discoveryError != null) return _discoveryError;
                if (_devices.Count > 0) return null;
                return _receivers.Values.Any(receiver => receiver.ConnectionFailed)
                    ? "暂未连接到同一小米账号的设备，请确认两端在同一局域网后刷新。"
                    : null;
            }
        }
    }

    public IReadOnlyList<TransferSnapshot> Transfers
    {
        get { lock (_gate) return [.. _transfers.Select(item => item.Snapshot)]; }
    }

    public event Action? Changed;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            if (_discovery != null) return;
            _discoveryPending = true;
            _discovery = Task.Run(DiscoverAsync);
        }
    }

    public void Refresh()
    {
        lock (_gate)
        {
            if (_stopping != null || _discovery == null) return;
            _discoveryPending = true;
            if (_refresh.CurrentCount == 0) _refresh.Release();
            foreach (var receiver in _receivers.Values)
            {
                if (receiver.Retry is { CurrentCount: 0 } retry) retry.Release();
            }
        }
    }

    private async Task DiscoverAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                var found = await _transport.DiscoverAsync(token);
                token.ThrowIfCancellationRequested();
                await UpdateDevicesAsync(found);
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested) return;
                lock (_gate) _discoveryError = "发现设备失败，请检查局域网连接后刷新。";
            }

            // 初次发现和手动刷新保持连接中，定时扫描不反复闪动已稳定的设备状态。
            lock (_gate) _discoveryPending = _refresh.CurrentCount != 0;
            Changed?.Invoke();
            try
            {
                var remaining = DiscoveryInterval - Stopwatch.GetElapsedTime(started);
                await _refresh.WaitAsync(remaining > TimeSpan.Zero ? remaining : DiscoveryInterval, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task UpdateDevicesAsync(IReadOnlyList<TransferDevice> found)
    {
        Receiver[] expired;
        lock (_gate)
        {
            // 只计算成功发现时的连续缺席。已认证的连接可能暂时停止广播。
            foreach (var receiver in _receivers.Values)
                receiver.Misses = receiver.Connected ? 0 : receiver.Misses + 1;

            foreach (var device in found)
            {
                if (!_receivers.TryGetValue(device.Id, out var receiver))
                {
                    receiver = new Receiver(device, _lifetime.Token);
                    _receivers.Add(device.Id, receiver);
                    receiver.Loop = Task.Run(() => ListenAsync(receiver));
                }
                receiver.Device = device;
                receiver.Misses = 0;
            }

            expired = [.. _receivers.Values.Where(receiver => receiver.Misses >= 2)];
            foreach (var receiver in expired)
                _receivers.Remove(receiver.Device.Id);

            UpdateAuthenticatedDevices();
            _discoveryError = null;
        }

        // 下一轮发现可能重新遇到同一 ID，先等旧监听器完全退出。
        await Task.WhenAll(expired.Select(receiver => receiver.StopAsync()));
    }

    // 广播只用于定位，发送列表只使用通过同账号认证的设备。
    private void UpdateAuthenticatedDevices()
    {
        _devices = [.. _receivers.Values.Select(receiver => receiver.AuthenticatedDevice)
            .OfType<TransferDevice>()
            .OrderBy(device => device.Name, _byName).ThenBy(device => device.Id, StringComparer.Ordinal)];
    }

    private async Task ListenAsync(Receiver receiver)
    {
        var token = receiver.Lifetime.Token;
        var delay = InitialRetryDelay;
        while (!token.IsCancellationRequested)
        {
            var phase = await ReceiveOnceAsync(receiver, token);
            if (token.IsCancellationRequested) return;
            if (phase is not (null or TransferPhase.Failed))
            {
                delay = InitialRetryDelay;
                continue;
            }

            // 只唤醒当前正在退避的连接，不把这次刷新留给以后的失败。
            using var retry = new SemaphoreSlim(0, 1);
            lock (_gate)
            {
                receiver.ConnectionFailed = phase == null;
                receiver.Retry = retry;
                // 监听失败后只保留设备目录中的名称。重新通过认证才能恢复操作。
                if (receiver.AuthenticatedDevice != null)
                {
                    receiver.AuthenticatedDevice = null;
                    UpdateAuthenticatedDevices();
                }
            }
            Changed?.Invoke();
            try
            {
                bool refreshed = await retry.WaitAsync(delay, token);
                delay = refreshed ? InitialRetryDelay : TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                lock (_gate) receiver.Retry = null;
            }
            Changed?.Invoke();
        }
    }

    private async Task<TransferPhase?> ReceiveOnceAsync(Receiver receiver, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        var requestToken = request.Token;
        TransferDevice device;
        lock (_gate) device = receiver.Device;
        Transfer? transfer = null;

        void Authenticated(TransferDevice verified)
        {
            lock (_gate)
            {
                if (requestToken.IsCancellationRequested) return;
                receiver.Connected = true;
                receiver.ConnectionFailed = false;
                receiver.AuthenticatedDevice = verified;
                UpdateAuthenticatedDevices();
            }
            Changed?.Invoke();
        }

        Task<string?> OfferAsync(IReadOnlyList<TransferFile> files)
        {
            TransferSnapshot offer;
            lock (_gate)
            {
                if (requestToken.IsCancellationRequested || transfer != null ||
                    !receiver.Connected || receiver.AuthenticatedDevice is not { } peer)
                    return Task.FromResult<string?>(null);
                // 监听可能早于设置变更。收到已认证设备的清单时固定确认方式和整批文件的目录。
                var phase = _autoReceive ? TransferPhase.Transferring : TransferPhase.WaitingForConfirmation;
                offer = new TransferSnapshot(Guid.NewGuid(), TransferDirection.Receive,
                    peer, [.. files], new TransferProgress(phase, 0, files.Sum(f => f.Size)), _destination);
                transfer = new Transfer(offer, request);
                _transfers.Add(transfer);
            }
            if (offer.Progress.Phase == TransferPhase.WaitingForConfirmation)
                return ConfirmAsync(transfer, requestToken);

            Changed?.Invoke();
            return Task.FromResult(requestToken.IsCancellationRequested ? null : offer.Destination);
        }

        Exception? failure = null;
        try
        {
            await _transport.ReceiveAsync(device, Authenticated, OfferAsync,
                progress => { if (transfer != null) Report(transfer, progress); }, requestToken);
        }
        catch (Exception error)
        {
            failure = error;
        }

        // 对端可能在确认框仍打开时断开，协议层此时可以先于确认回调返回。
        bool cancelled = requestToken.IsCancellationRequested;
        await request.CancelAsync();
        // 正常收完文件时立即重建监听，只有退避重试才撤下可操作的目标。
        lock (_gate) receiver.Connected = false;
        if (transfer == null) return null;
        var result = Finish(transfer, failure, cancelled);
        await transfer.Cancelling;
        return result.Progress.Phase;
    }

    private async Task<string?> ConfirmAsync(Transfer transfer, CancellationToken token)
    {
        var offer = transfer.Snapshot;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConfirmationTimeout);
        Changed?.Invoke();
        if (token.IsCancellationRequested) return null;
        bool accepted = false;
        try
        {
            accepted = await _confirm(offer, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }

        if (token.IsCancellationRequested) return null;
        if (timeout.IsCancellationRequested)
        {
            Finish(transfer, new TimeoutException(), false);
            return null;
        }
        if (!accepted)
        {
            Finish(transfer, new TransferDeclinedException(), false);
            return null;
        }

        return Report(transfer, offer.Progress with { Phase = TransferPhase.Transferring })
            ? offer.Destination : null;
    }

    public Task<TransferSnapshot> SendAsync(TransferDevice device, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException("请选择要发送的文件。", nameof(paths));
        string[] selected = [.. paths];
        var snapshot = new TransferSnapshot(Guid.NewGuid(), TransferDirection.Send, device,
            [.. selected.Select(path => new TransferFile(Path.GetFileName(path), 0))],
            new TransferProgress(TransferPhase.Preparing, 0, 0));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            var transfer = new Transfer(snapshot, request);
            _transfers.Add(transfer);
            _sends.RemoveAll(task => task.IsCompleted);
            var sending = Task.Run(() => SendCoreAsync(transfer, selected, request));
            _sends.Add(sending);
            return sending;
        }
    }

    private async Task<TransferSnapshot> SendCoreAsync(Transfer transfer, string[] paths, CancellationTokenSource request)
    {
        using (request)
        {
            Changed?.Invoke();
            Exception? failure = null;
            try
            {
                request.Token.ThrowIfCancellationRequested();
                await _transport.SendAsync(transfer.Snapshot.Device, paths, progress => Report(transfer, progress), request.Token);
            }
            catch (Exception error)
            {
                failure = error;
            }

            var result = Finish(transfer, failure, request.IsCancellationRequested);
            await transfer.Cancelling;
            return result;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            var transfer = _transfers.Find(item => item.Snapshot.Id == id);
            if (transfer?.Request is { IsCancellationRequested: false } request)
                transfer.Cancelling = request.CancelAsync();
        }
    }

    private bool Report(Transfer transfer, TransferProgress progress)
    {
        lock (_gate)
        {
            var current = transfer.Snapshot;
            if (transfer.Request is not { IsCancellationRequested: false } || progress.Phase >= TransferPhase.Completed ||
                progress.Phase < current.Progress.Phase || progress.BytesTransferred < current.Progress.BytesTransferred)
                return false;
            transfer.Snapshot = current with { Progress = progress };
        }
        Changed?.Invoke();
        return true;
    }

    private TransferSnapshot Finish(Transfer transfer, Exception? failure, bool cancelled)
    {
        lock (_gate)
        {
            var current = transfer.Snapshot;
            if (current.IsFinished) return current;
            var (phase, message) = failure switch
            {
                null when current.Direction == TransferDirection.Receive &&
                    current.Progress.Phase == TransferPhase.WaitingForConfirmation =>
                    (TransferPhase.Failed, "接收请求已失效，请对方重新发送。"),
                null => (TransferPhase.Completed, null),
                RemoteCancelledException => (TransferPhase.Cancelled, "对方已取消传输。"),
                _ when cancelled => (TransferPhase.Cancelled, null),
                TransferDeclinedException => (TransferPhase.Declined, null),
                TransferDeviceUnavailableException error => (TransferPhase.Failed, error.Message),
                TimeoutException or OperationCanceledException => (TransferPhase.Failed,
                    current.Progress.Phase == TransferPhase.WaitingForConfirmation ? "等待确认超时，请重试。" : "传输超时，请重试。"),
                UnauthorizedAccessException => (TransferPhase.Failed, "无法访问文件，请检查权限后重试。"),
                _ => (TransferPhase.Failed, "传输失败，请检查设备连接和文件后重试。")
            };
            var progress = current.Progress with { Phase = phase };
            if (phase == TransferPhase.Completed)
                progress = progress with { BytesTransferred = progress.TotalBytes };
            transfer.Snapshot = current with { Progress = progress, Error = message };
            transfer.Request = null;
        }
        Changed?.Invoke();
        return transfer.Snapshot;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_stopping ??= Task.Run(StopAsync));
    }

    private async Task StopAsync()
    {
        await _lifetime.CancelAsync();
        if (_discovery != null) await _discovery;
        await Task.WhenAll(_receivers.Values.Select(receiver => receiver.StopAsync()).Concat(_sends));
        _refresh.Dispose();
        _lifetime.Dispose();
    }

    private sealed class Receiver(TransferDevice device, CancellationToken token)
    {
        public TransferDevice Device = device;
        public TransferDevice? AuthenticatedDevice;
        public bool Connected;
        public bool ConnectionFailed;
        public SemaphoreSlim? Retry;
        public int Misses;
        public readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        public Task Loop = Task.CompletedTask;

        public async Task StopAsync()
        {
            await Lifetime.CancelAsync();
            await Loop;
            Lifetime.Dispose();
        }
    }

    private sealed class Transfer(TransferSnapshot snapshot, CancellationTokenSource request)
    {
        public TransferSnapshot Snapshot = snapshot;
        public CancellationTokenSource? Request = request;
        public Task Cancelling = Task.CompletedTask;
    }
}
