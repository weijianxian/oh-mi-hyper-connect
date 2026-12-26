using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("OhMyHyperConnect.Tests")]

namespace OhMyHyperConnect.Core.Transfers;

/// <summary>管理一次登录期间的设备发现、接收监听及收发记录。</summary>
public sealed partial class TransferSession : IAsyncDisposable
{
    private readonly ITransferTransport _transport;
    private readonly Func<TransferSnapshot, CancellationToken, Task<bool>> _confirm;
    private string _destination;
    private bool _autoReceive;
    private bool _separateReceiveFolders;
    private readonly Lock _gate = new();
    private CancellationTokenSource _lifetime = new();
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
    private IReadOnlyList<RememberedDevice> _remembered = [];
    private readonly Dictionary<string, DeviceReconnectHint> _rejectedHints = new(StringComparer.Ordinal);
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

    public bool SeparateReceiveFolders
    {
        get { lock (_gate) return _separateReceiveFolders; }
        set { lock (_gate) _separateReceiveFolders = value; }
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

    public void UpdateReconnectDevices(DeviceCacheSnapshot snapshot)
    {
        lock (_gate)
        {
            _remembered = snapshot.Devices.Where(device => device.ReconnectHint != null)
                .Take(DeviceCacheSnapshot.MaxDevices).ToArray();
            foreach (var (id, hint) in _rejectedHints)
                if (!_remembered.Any(item => item.StableId == id && SameRoute(hint, item.ReconnectHint)))
                    _rejectedHints.Remove(id);
        }
    }

    // 正常收件后立即重建监听时，UI 可能仍持有上次的认证时间。其余网络和身份字段必须一致。
    private static bool SameRoute(DeviceReconnectHint hint, DeviceReconnectHint? other) =>
        other != null && (hint == other || hint with { VerifiedAt = other.VerifiedAt } == other);

    private bool CanReconnect(TransferDevice device) => device.ReconnectHint is { } hint &&
        !SameRoute(hint, _rejectedHints.GetValueOrDefault(device.StableId)) &&
        _remembered.Any(known => known.StableId == device.StableId && SameRoute(hint, known.ReconnectHint));

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            if (_started) return;
            _started = true;
            if (_pauseTask == null) StartDiscovery();
        }
    }

    private void StartDiscovery()
    {
        var token = _lifetime.Token;
        _discoveryPending = true;
        _discovery = Task.Run(() => DiscoverAsync(token));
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

    private async Task DiscoverAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                IReadOnlyList<RememberedDevice> remembered;
                lock (_gate) remembered = _remembered;
                var found = await _transport.DiscoverAsync(remembered, token);
                token.ThrowIfCancellationRequested();
                await UpdateDevicesAsync(found, token);
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (token.IsCancellationRequested) return;
                    _discoveryError = error is LanAdapterException
                        ? error.Message : "发现设备失败，请检查局域网连接后刷新。";
                }
            }

            // 初次发现和手动刷新保持连接中，定时扫描不反复闪动已稳定的设备状态。
            lock (_gate)
            {
                if (token.IsCancellationRequested) return;
                _discoveryPending = _refresh.CurrentCount != 0;
            }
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

    private async Task UpdateDevicesAsync(IReadOnlyList<TransferDevice> found, CancellationToken token)
    {
        Receiver[] expired;
        lock (_gate)
        {
            if (token.IsCancellationRequested) return;
            // 只计算成功发现时的连续缺席。已认证的连接可能暂时停止广播。
            foreach (var receiver in _receivers.Values)
                receiver.Misses = receiver.Connected ? 0 : receiver.Misses + 1;

            foreach (var device in found)
            {
                if (device.ReconnectHint != null && (!CanReconnect(device) ||
                    _receivers.Values.Any(other => other.Device.Id != device.Id &&
                        other.AuthenticatedDevice?.StableId == device.StableId))) continue;
                if (!_receivers.TryGetValue(device.Id, out var receiver))
                {
                    receiver = new Receiver(device, token);
                    _receivers.Add(device.Id, receiver);
                    receiver.Loop = Task.Run(() => ListenAsync(receiver));
                }
                // 对端再次广播时，立即唤醒按历史地址退避的监听器。
                if (receiver.Device.ReconnectHint is { } previousHint &&
                    (!SameRoute(previousHint, device.ReconnectHint) || receiver.Device.StableId != device.StableId) &&
                    receiver.Retry is { CurrentCount: 0 } retry) retry.Release();
                receiver.Device = device;
                receiver.Misses = 0;
            }

            expired = [.. _receivers.Values.Where(receiver => receiver.Misses >= 2 ||
                receiver.Misses > 0 && receiver.Device.ReconnectHint != null)];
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
            if (token.IsCancellationRequested || IsPaused) return;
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
                if (receiver.Device.ReconnectHint != null && delay < TimeSpan.FromSeconds(30))
                    delay = TimeSpan.FromSeconds(30);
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
        lock (_gate)
        {
            if (_pauseTask != null || requestToken.IsCancellationRequested) return null;
            device = receiver.Device;
            if (device.ReconnectHint != null && !CanReconnect(device)) return null;
        }
        Transfer? transfer = null;

        void Authenticated(TransferDevice verified)
        {
            lock (_gate)
            {
                if (_pauseTask != null || requestToken.IsCancellationRequested) return;
                if (device.ReconnectHint != null && (verified.StableId != device.StableId || !CanReconnect(device)))
                    throw new TransferDeviceUnavailableException();
                if (device.ReconnectHint != null && _receivers.Values.Any(other => other != receiver &&
                    other.AuthenticatedDevice?.StableId == verified.StableId))
                    throw new OperationCanceledException("设备已通过另一条连接上线。");
                if (device.ReconnectHint == null) _rejectedHints.Remove(verified.StableId);
                receiver.Connected = true;
                receiver.ConnectionFailed = false;
                if (device.ReconnectHint != null && verified.ReconnectHint != null &&
                    receiver.Device.ReconnectHint == device.ReconnectHint)
                    receiver.Device = device with { ReconnectHint = verified.ReconnectHint };
                // 正常收完一批会重建监听，沿用仍在线的代次。退避时已撤下旧目标，再认证须换代。
                var previous = receiver.AuthenticatedDevice;
                if (previous != verified || previous?.ReconnectHint != verified.ReconnectHint)
                {
                    var generation = previous != null && previous.Id == verified.Id && previous.StableId == verified.StableId
                        ? previous.ConnectionGeneration : Guid.NewGuid();
                    receiver.AuthenticatedDevice = verified with { ConnectionGeneration = generation };
                }
                UpdateAuthenticatedDevices();
            }
            Changed?.Invoke();
        }

        async Task<ReceiveDestination?> OfferAsync(IReadOnlyList<TransferFile> files)
        {
            ReceiveDestination destination;
            TransferPhase phase;
            lock (_gate)
            {
                if (_pauseTask != null || requestToken.IsCancellationRequested || transfer != null ||
                    !receiver.Connected || receiver.AuthenticatedDevice is not { } peer)
                    return null;
                // 监听可能早于设置变更。收到已认证设备的清单时固定确认方式和整批文件的目录。
                var id = Guid.NewGuid();
                var started = DateTimeOffset.UtcNow;
                var directory = _destination;
                if (_separateReceiveFolders)
                {
                    var time = started.ToLocalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    directory = Path.Combine(directory, $"互传_{time}_{id.ToString("N")[..8]}");
                }
                destination = new ReceiveDestination(directory, _separateReceiveFolders);
                phase = _autoReceive ? TransferPhase.Transferring : TransferPhase.WaitingForConfirmation;
                var offer = new TransferSnapshot(id, TransferDirection.Receive, peer, [.. files],
                    new TransferProgress(phase, 0, files.Sum(f => f.Size)), directory) { StartedAt = started };
                transfer = new Transfer(offer, request);
                _transfers.Add(transfer);
            }
            if (phase == TransferPhase.Transferring)
                Changed?.Invoke();
            else if (!await ConfirmAsync(transfer, requestToken))
                return null;
            return requestToken.IsCancellationRequested || IsPaused ? null : destination;
        }

        IReadOnlyList<string>? received = null;
        Exception? failure = null;
        try
        {
            received = await _transport.ReceiveBatchAsync(device, Authenticated, OfferAsync,
                progress => { if (transfer != null) Report(transfer, progress); }, requestToken);
        }
        catch (Exception error)
        {
            failure = error;
        }

        // 对端可能在确认框仍打开时断开，协议层此时可以先于确认回调返回。
        bool cancelled = requestToken.IsCancellationRequested;
        try { await request.CancelAsync(); }
        catch (Exception error) { failure ??= error; }
        // 正常收完文件时立即重建监听，只有退避重试才撤下可操作的目标。
        lock (_gate)
        {
            receiver.Connected = false;
            if (failure is TransferDeviceUnavailableException && device.ReconnectHint is { } hint &&
                CanReconnect(device)) _rejectedHints[device.StableId] = hint;
        }
        if (transfer == null) return null;
        var result = Finish(transfer, failure, cancelled, received);
        await transfer.Cancelling;
        return result.Progress.Phase;
    }

    private async Task<bool> ConfirmAsync(Transfer transfer, CancellationToken token)
    {
        var offer = transfer.Snapshot;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConfirmationTimeout);
        Changed?.Invoke();
        if (token.IsCancellationRequested || IsPaused) return false;
        bool accepted = false;
        try
        {
            accepted = await _confirm(offer, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }

        if (token.IsCancellationRequested || IsPaused) return false;
        if (timeout.IsCancellationRequested)
        {
            Finish(transfer, new TimeoutException(), false);
            return false;
        }
        if (!accepted)
        {
            Finish(transfer, new TransferDeclinedException(), false);
            return false;
        }

        return Report(transfer, offer.Progress with { Phase = TransferPhase.Transferring });
    }

    public Task<TransferSnapshot> SendAsync(TransferDevice device, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException("请选择要发送的文件。", nameof(paths));
        CancellationToken lifetime;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            if (_pauseTask != null) throw new InvalidOperationException("局域网互联已暂停，请恢复后再发送。");
            lifetime = _lifetime.Token;
        }
        string[] selected = [.. paths];
        var snapshot = new TransferSnapshot(Guid.NewGuid(), TransferDirection.Send, device,
            [.. selected.Select(path => new TransferFile(Path.GetFileName(path), 0))],
            new TransferProgress(TransferPhase.Preparing, 0, 0));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping != null, this);
            // 复制清单期间可能已断线重连。核对代次与登记发送任务共用同一把锁。
            if (lifetime.IsCancellationRequested || !CanSubmit(device))
                throw new TransferDeviceUnavailableException();
            var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
            var transfer = new Transfer(snapshot, request);
            _transfers.Add(transfer);
            _sends.RemoveAll(task => task.IsCompleted);
            var sending = Task.Run(() => SendCoreAsync(transfer, selected, request, lifetime));
            _sends.Add(sending);
            return sending;
        }
    }

    private bool CanSubmit(TransferDevice device)
    {
        if (device.ConnectionGeneration != Guid.Empty) return _devices.Any(device.IsSameConnection);
        // 兼容自行构造设备的旧调用。发现模式下，暂停恢复后仍须等本轮认证。
        return _pauseVersion == 0 || !_started ||
            _devices.Any(item => item.Id == device.Id && item.StableId == device.StableId);
    }

    private async Task<TransferSnapshot> SendCoreAsync(Transfer transfer, string[] paths,
        CancellationTokenSource request, CancellationToken lifetime)
    {
        using (request)
        {
            Changed?.Invoke();
            Exception? failure = null;
            try
            {
                lifetime.ThrowIfCancellationRequested();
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
            if (transfer.Request == null || progress.Phase >= TransferPhase.Completed ||
                progress.Phase < current.Progress.Phase || progress.BytesTransferred < current.Progress.BytesTransferred)
                return false;

            // 文件提交和取消可能相邻。保留已经落盘的结果，不让迟到的进度改变任务终态。
            if (current.Direction == TransferDirection.Receive && current.Progress.Phase >= TransferPhase.Transferring &&
                progress.SavedPath is { Length: > 0 } path)
            {
                transfer.RecordSavedFile(path, progress.SavedFile);
            }
            if (_pauseTask != null || transfer.Request.IsCancellationRequested) return false;

            var files = current.Files;
            if (current.Direction == TransferDirection.Send)
            {
                if (files.Count == 1 && files[0].Size == 0 && progress.TotalBytes > 0)
                    files = [files[0] with { Size = progress.TotalBytes }];
                else if (progress.PreparedFiles is { } prepared && prepared.Count == files.Count &&
                    prepared.Select(file => file.Name).SequenceEqual(files.Select(file => file.Name)) &&
                    prepared.All(file => file.Size >= 0) && prepared.Sum(file => (decimal)file.Size) == progress.TotalBytes)
                    files = [.. prepared];
            }
            if (progress.PreparedFiles != null || progress.SavedPath != null || progress.SavedFile != null)
                progress = progress with { PreparedFiles = null, SavedPath = null, SavedFile = null };
            transfer.Snapshot = current with { Progress = progress, Files = files };
        }
        Changed?.Invoke();
        return true;
    }

    private TransferSnapshot Finish(Transfer transfer, Exception? failure, bool cancelled,
        IReadOnlyList<string>? received = null)
    {
        lock (_gate)
        {
            var current = transfer.Snapshot;
            if (current.IsFinished) return current;
            cancelled |= _pauseTask != null;
            var (phase, message) = failure switch
            {
                null when cancelled && current.Direction == TransferDirection.Receive &&
                    (received == null || received.Count < current.Files.Count) => (TransferPhase.Cancelled, null),
                null when current.Direction == TransferDirection.Receive &&
                    current.Progress.Phase == TransferPhase.WaitingForConfirmation =>
                    (TransferPhase.Failed, "接收请求已失效，请对方重新发送。"),
                null => (TransferPhase.Completed, null),
                RemoteCancelledException => (TransferPhase.Cancelled, "对方已取消传输。"),
                _ when cancelled => (TransferPhase.Cancelled, null),
                TransferDeclinedException => (TransferPhase.Declined, null),
                TransferDeviceUnavailableException error => (TransferPhase.Failed, error.Message),
                LanAdapterException error => (TransferPhase.Failed, error.Message),
                ReceiveFolderException error => (TransferPhase.Failed, error.Message),
                ReceiveSpaceException error => (TransferPhase.Failed, error.Message),
                TimeoutException or OperationCanceledException => (TransferPhase.Failed,
                    current.Progress.Phase == TransferPhase.WaitingForConfirmation ? "等待确认超时，请重试。" : "传输超时，请重试。"),
                UnauthorizedAccessException => (TransferPhase.Failed, "无法访问文件，请检查权限后重试。"),
                _ => (TransferPhase.Failed, "传输失败，请检查设备连接和文件后重试。")
            };
            var progress = current.Progress with { Phase = phase };
            if (phase == TransferPhase.Completed)
                progress = progress with { BytesTransferred = progress.TotalBytes };
            var saved = phase == TransferPhase.Completed && received is { Count: > 0 } ? received : transfer.Saved;
            string[] paths = saved == null ? [] : [.. saved.Take(current.Files.Count)];
            transfer.Snapshot = current with
            {
                Progress = progress,
                Error = message,
                Duration = Stopwatch.GetElapsedTime(transfer.Started),
                ReceivedPaths = paths,
                ReceivedFiles = transfer.TakeReceipts(paths)
            };
            transfer.Saved = null;
            transfer.Request = null;
        }
        Changed?.Invoke();
        return transfer.Snapshot;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_stopping ??= StopAsync());
    }

    private async Task StopAsync()
    {
        try { await (_pauseTask ??= StopNetworkAsync()).ConfigureAwait(false); }
        finally { _refresh.Dispose(); }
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
            using (Lifetime)
                await Task.WhenAll(Lifetime.CancelAsync(), Loop).ConfigureAwait(false);
        }
    }

    private sealed class Transfer(TransferSnapshot snapshot, CancellationTokenSource request)
    {
        public readonly long Started = Stopwatch.GetTimestamp();
        public List<string>? Saved;
        private Dictionary<string, ReceivedFile>? _receipts;
        public TransferSnapshot Snapshot = snapshot.StartedAt.HasValue
            ? snapshot : snapshot with { StartedAt = DateTimeOffset.UtcNow };
        public CancellationTokenSource? Request = request;
        public Task Cancelling = Task.CompletedTask;

        public void RecordSavedFile(string path, ReceivedFile? receipt)
        {
            Saved ??= [];
            if (Saved.Count >= Snapshot.Files.Count) return;
            Saved.Add(path);
            if (receipt == null || receipt.Path != path || receipt.Stamp.Index == 0 ||
                receipt.Stamp.Length != receipt.Original.Size) return;
            _receipts ??= new(StringComparer.Ordinal);
            _receipts.TryAdd(path, receipt);
        }

        public IReadOnlyList<ReceivedFile> TakeReceipts(string[] paths)
        {
            if (_receipts == null) return [];
            // 乱序、同名和部分成功均以实际路径和原条目引用关联，每份凭据至多使用一次。
            var remaining = new HashSet<TransferFile>(Snapshot.Files, ReferenceEqualityComparer.Instance);
            var receipts = new List<ReceivedFile>(_receipts.Count);
            foreach (var path in paths)
            {
                if (_receipts.Remove(path, out var receipt) && remaining.Remove(receipt.Original))
                    receipts.Add(receipt);
            }
            _receipts = null;
            return receipts.AsReadOnly();
        }
    }
}
