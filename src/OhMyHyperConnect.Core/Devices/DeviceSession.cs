using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>每张在线设备卡独占一个会话。剪贴板订阅和退订使用启动时的上下文。</summary>
public sealed partial class DeviceSession(TransferDevice device, IDeviceTransport transport, ITextClipboard clipboard,
    Func<IPhoneNotificationSink>? openNotifications = null)
    : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopQueries = new();
    private Task _appQueryFinished = Task.CompletedTask;
    private Task _powerQueryFinished = Task.CompletedTask;
    private CancellationTokenSource? _clipboardStop;
    private Task<string?> _clipboardTask = Task.FromResult<string?>(null);
    private CancellationTokenSource? _notificationStop;
    private NotificationReceiver? _notificationReceiver;
    private Task<string?> _notificationTask = Task.FromResult<string?>(null);
    private CancellationTokenSource? _screenStop;
    private const int InputCapacity = 64;
    private Channel<ScreenInput>? _screenInput;
    private Task<string?> _screenTask = Task.FromResult<string?>(null);
    private Task? _shutdown;

    public Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (transport is not IRecentAppsTransport apps) throw new NotSupportedException();
            return QueueQuery(apps.GetRecentAppsAsync, ref _appQueryFinished, cancellationToken);
        }
    }

    public Task<DevicePower?> GetDevicePowerAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (transport is not IDevicePowerTransport power) return Task.FromResult<DevicePower?>(null);
            return QueueQuery(power.GetDevicePowerAsync, ref _powerQueryFinished, cancellationToken);
        }
    }

    // 同类请求等待前一次逻辑通道关闭。不同业务独立排队，只留完成信号，避免持有查询内容。
    private Task<T> QueueQuery<T>(Func<TransferDevice, CancellationToken, Task<T>> query,
        ref Task tail, CancellationToken cancellationToken)
    {
        var previous = tail;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tail = finished.Task;
        return RunAsync();

        async Task<T> RunAsync()
        {
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopQueries.Token);
                await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                request.Token.ThrowIfCancellationRequested();
                var results = await query(device, request.Token).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
                return results;
            }
            finally { finished.TrySetResult(); }
        }
    }

    private async Task StopQueriesAsync()
    {
        using (_stopQueries)
            await Task.WhenAll(_stopQueries.CancelAsync(), _appQueryFinished, _powerQueryFinished,
                _relayQueryFinished, _remoteFilesFinished, _screenListener ?? Task.CompletedTask).ConfigureAwait(false);
    }

    public Task<string?> StartClipboardAsync(Action ready)
    {
        return StartClipboardAsync(ready, default);
    }

    public void StopClipboard()
    {
        lock (_gate)
        {
            if (_clipboardStop == null) return;
            _clipboardOutbox = null;
            _clipboardTask = CancelAsync(_clipboardStop, _clipboardTask);
            _clipboardStop = null;
        }
    }

    private async Task<string?> SyncClipboardAsync(Action ready, CancellationTokenSource stop, Task previous)
    {
        var options = _clipboardOptions;
        // 等旧订阅退出，并让启动方先保存任务，再允许 ready 回调重入会话。
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        var token = stop.Token;
        if (token.IsCancellationRequested) return null;
        var local = clipboard as IContentClipboard;
        var remote = transport as IClipboardContentTransport;
        var extended = local != null && remote != null;
        if (options != default && !extended) return "当前连接仅支持纯文本剪贴板。";
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = Channel.CreateBounded<ClipboardContent>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        void Copied(ClipboardContent content)
        {
            if (!token.IsCancellationRequested && content.For(options) is { } allowed)
                changes.Writer.TryWrite(allowed);
        }

        void TextCopied(string text) => Copied(new ClipboardContent(text));
        ClipboardWrite PrepareWrite()
        {
            var write = local!.PrepareWrite();
            return (content, ct) => !token.IsCancellationRequested && content.For(options) is { } allowed
                ? write(allowed, ct) : Task.CompletedTask;
        }
        void Connected() => connected.TrySetResult();

        var outbox = new ClipboardOutbox(changes.Reader.ReadAllAsync(), token);
        var sync = Task.Run(() => extended
            ? remote!.SyncClipboardAsync(device, options, outbox, PrepareWrite, Connected, token)
            : transport.SyncClipboardAsync(device, changes.Reader.ReadAllAsync().Select(item => item.Text!),
                clipboard.SetTextAsync, Connected, token), token);
        var subscribed = false;
        IDisposable? subscription = null;
        try
        {
            // 连接得到对端确认后才监听本机，不回放开启前的剪贴板。
            if (await Task.WhenAny(connected.Task, sync) == connected.Task && !sync.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                if (extended) subscription = local!.Subscribe(options, Copied);
                else clipboard.TextCopied += TextCopied;
                subscribed = true;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_clipboardStop == stop && outbox.IsReady && !sync.IsCompleted) _clipboardOutbox = outbox;
                }
                if (!sync.IsCompleted) ready();
            }
            await sync;
            return token.IsCancellationRequested ? null : "剪贴板同步已断开，请重新开启。";
        }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
        catch (ClipboardUnavailableException error) { return error.Message; }
        catch (TransferDeviceUnavailableException error) { return error.Message; }
        catch (Exception) { return "无法同步剪贴板，请检查设备连接后重新开启。"; }
        finally
        {
            lock (_gate)
            {
                if (_clipboardOutbox == outbox) _clipboardOutbox = null;
            }
            if (subscribed && !extended) clipboard.TextCopied -= TextCopied;
            subscription?.Dispose();
            await stop.CancelAsync();
            changes.Writer.TryComplete();
            await sync.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public Task<string?> StartNotificationsAsync(IReadOnlyList<string> packages, Action<NotificationSubscription> changed)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (_notificationStop != null && !_notificationTask.IsCompleted) return _notificationTask;
            ArgumentNullException.ThrowIfNull(changed);
            var requested = NotificationApps.CopyValid(packages) ??
                throw new ArgumentException("请选择有效应用。", nameof(packages));
            _notificationStop?.Dispose();
            _notificationStop = new CancellationTokenSource();
            _notificationReceiver = new NotificationReceiver(requested, _notificationStop.Token);
            return _notificationTask = SyncNotificationsAsync(requested, changed, _notificationReceiver,
                _notificationStop, _notificationTask);
        }
    }

    /// <summary>同步收紧本机接收范围，异步通知手机。返回 false 时需要按新选择启动订阅。</summary>
    public bool UpdateNotificationPackages(IReadOnlyList<string> packages)
    {
        var requested = NotificationApps.CopyValid(packages) ??
            throw new ArgumentException("请选择有效应用。", nameof(packages));
        lock (_gate)
            return !_notificationTask.IsCompleted && _notificationReceiver?.TrySelect(requested) == true;
    }

    public void StopNotifications()
    {
        lock (_gate)
        {
            if (_notificationStop == null) return;
            _notificationReceiver = null;
            _notificationTask = CancelAsync(_notificationStop, _notificationTask);
            _notificationStop = null;
        }
    }

    private async Task<string?> SyncNotificationsAsync(IReadOnlyList<string> packages,
        Action<NotificationSubscription> changed, NotificationReceiver receiver, CancellationTokenSource stop, Task previous)
    {
        // 快速开关时等旧的退订和通知清理完成，避免旧请求撤销新订阅。
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        var token = stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await RunNotificationAttemptAsync(packages, changed, receiver, token);
                    return token.IsCancellationRequested ? null : "通知同步已断开，请重新开启。";
                }
                catch (NotificationUnavailableException error) when (!token.IsCancellationRequested)
                {
                    // 手机拒绝旧选择后的退订期间，用户可能已保存新选择。只重启尚未处理的新版本。
                    if (receiver.NewSelectionAfter(error.FailedSelectionVersion) is not { } latest)
                        return error.Message;
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested) return null;
                        packages = latest;
                        _notificationReceiver = receiver = new NotificationReceiver(latest, token);
                    }
                }
            }
            return null;
        }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
        catch (TransferDeviceUnavailableException error) { return error.Message; }
        catch (Exception) { return "无法同步通知，请检查手机的互联互通设置和网络连接。"; }
        finally { await stop.CancelAsync(); }
    }

    private async Task RunNotificationAttemptAsync(IReadOnlyList<string> packages,
        Action<NotificationSubscription> changed, NotificationReceiver receiver, CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = attempt.Token;
        var sync = Task.Run(async () =>
        {
            IPhoneNotificationSink? sink = null;
            try
            {
                token.ThrowIfCancellationRequested();
                sink = openNotifications?.Invoke() ??
                    throw new NotificationUnavailableException("当前环境无法显示 Windows 通知。");
                await transport.SyncNotificationsAsync(device, packages, receiver.Confirm,
                    notification => receiver.Receive(notification, sink), token, receiver.Selections);
            }
            finally
            {
                // 对端主动结束时先封闭回调，再等待本组通知异步清理。
                receiver.Close();
                if (sink != null) await sink.DisposeAsync();
            }
        });
        try
        {
            await foreach (var update in receiver.Updates.ReadAllAsync(token))
                if (!token.IsCancellationRequested && !sync.IsCompleted && receiver.IsCurrent(update)) changed(update);
            await sync;
        }
        finally
        {
            await attempt.CancelAsync();
            await sync.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public Task<string?> StartScreenAsync(Action<ReadOnlyMemory<byte>> display, Func<bool>? needsKeyFrame = null,
        ScreenInvitation? invitation = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (!_cameraTask.IsCompleted) return Task.FromResult<string?>("请先结束这台手机的相机预览。");
            if (invitation != null && (transport is not IIncomingScreenTransport ||
                _pendingScreen is not { Cancelled: false } pending || pending.Invitation != invitation ||
                !_screenTask.IsCompleted))
                return Task.FromResult<string?>("手机投屏邀请已失效。");
            if (_screenStop != null && !_screenTask.IsCompleted) return _screenTask;
            _screenStop?.Dispose();
            _screenInput = null;
            _screenStop = new CancellationTokenSource();
            // 窗口可能在确认回调返回前启动。领取只在此处执行一次，后台任务使用已领取的对象。
            if (invitation == null) WithdrawScreenInvitation();
            else
            {
                _pendingScreen!.ClaimedBy = _screenStop;
                _pendingScreen = null;
            }
            return _screenTask = MirrorScreenAsync(display, needsKeyFrame, invitation, _screenStop, _screenTask);
        }
    }

    public bool TrySendScreenInput(ScreenInput input)
    {
        if (input is ScreenInput.Text { Value: null or { Length: 0 or > ScreenInput.Text.MaxLength } })
            return false;
        lock (_gate)
        {
            if (_screenInput is null || _screenTask.IsCompleted) return false;
            // 弱网时先丢中间移动点。为当前指针的抬起始终保留一个位置。
            var pending = _screenInput.Reader.Count;
            if (pending >= 4 && input is ScreenInput.Pointer { Action: ScreenPointerAction.Drag }) return false;
            if (pending >= InputCapacity - 1 && input is not ScreenInput.Pointer { Action: ScreenPointerAction.Release })
                return false;
            return _screenInput.Writer.TryWrite(input);
        }
    }

    public void StopScreen()
    {
        lock (_gate)
        {
            WithdrawScreenInvitation();
            if (_screenStop == null) return;
            _screenInput = null;
            _screenTask = CancelAsync(_screenStop, _screenTask);
            _screenStop = null;
        }
    }

    private async Task<string?> MirrorScreenAsync(Action<ReadOnlyMemory<byte>> display, Func<bool>? needsKeyFrame,
        ScreenInvitation? invitation, CancellationTokenSource stop, Task previous)
    {
        var token = stop.Token;
        var input = Channel.CreateBounded<ScreenInput>(InputCapacity);
        var receiving = false;
        void ShowFrame(ReadOnlyMemory<byte> data)
        {
            if (!receiving)
            {
                lock (_gate)
                {
                    if (_screenStop != stop || token.IsCancellationRequested) return;
                    _screenInput = input;
                    receiving = true;
                }
            }
            if (!token.IsCancellationRequested) display(data);
        }

        try
        {
            // 取消后立即重开也要等上一条 CAST 通道关闭，避免占用两路手机投屏。
            await previous.ConfigureAwait(false);
            await Task.Run(() => invitation == null
                ? transport.MirrorScreenAsync(device, ShowFrame, token, input.Reader, needsKeyFrame)
                : ((IIncomingScreenTransport)transport).MirrorScreenAsync(
                    device, invitation, ShowFrame, token, input.Reader, needsKeyFrame), token).ConfigureAwait(false);
            return null;
        }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
        catch (ScreenLimitException error) { return error.Message; }
        catch (ScreenConnectionException error) { return error.Message; }
        catch (TransferDeviceUnavailableException error) { return error.Message; }
        catch (TimeoutException) { return "连接手机超时，请刷新设备后重试。"; }
        catch (OperationCanceledException) { return "与手机的连接已中断，请刷新设备后重试。"; }
        catch (Exception) { return "无法投屏，请检查手机的互联互通设置和网络连接。"; }
        finally
        {
            // 对端主动结束时也让旧画面回调失效，避免重连后交付上一条流的剩余数据。
            await stop.CancelAsync().ConfigureAwait(false);
            input.Writer.TryComplete();
            lock (_gate)
            {
                if (_screenInput == input) _screenInput = null;
            }
        }
    }

    private static async Task<string?> CancelAsync(CancellationTokenSource stop, Task<string?> work)
    {
        // 立即标记取消，回调在锁外执行。传输和取消回调都退出后才能释放令牌源。
        using (stop)
        {
            await Task.WhenAll(stop.CancelAsync(), work).ConfigureAwait(false);
            return await work.ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            // 离线和注销可能同时释放同一台设备，所有调用方都要等到各功能退出。
            if (_shutdown != null) return new ValueTask(_shutdown);
            StopClipboard();
            StopNotifications();
            StopScreen();
            StopCamera();
            StopLocalRingListener();
            _shutdown = Task.WhenAll(_clipboardTask, _notificationTask, _screenTask,
                _cameraTask, _localRingTask, StopQueriesAsync());
            return new ValueTask(_shutdown);
        }
    }
}
