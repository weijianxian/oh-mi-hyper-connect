using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>每张在线设备卡独占一个会话。剪贴板订阅和退订使用启动时的上下文。</summary>
public sealed class DeviceSession(TransferDevice device, IDeviceTransport transport, ITextClipboard clipboard)
    : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _clipboardStop;
    private Task<string?> _clipboardTask = Task.FromResult<string?>(null);
    private CancellationTokenSource? _screenStop;
    private const int InputCapacity = 64;
    private Channel<ScreenInput>? _screenInput;
    private Task<string?> _screenTask = Task.FromResult<string?>(null);
    private Task? _shutdown;

    public Task<string?> StartClipboardAsync(Action ready)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (_clipboardStop != null && !_clipboardTask.IsCompleted) return _clipboardTask;
            _clipboardStop?.Dispose();
            _clipboardStop = new CancellationTokenSource();
            return _clipboardTask = SyncClipboardAsync(ready, _clipboardStop, _clipboardTask);
        }
    }

    public void StopClipboard()
    {
        lock (_gate)
        {
            if (_clipboardStop == null) return;
            _clipboardTask = CancelAsync(_clipboardStop, _clipboardTask);
            _clipboardStop = null;
        }
    }

    private async Task<string?> SyncClipboardAsync(Action ready, CancellationTokenSource stop, Task previous)
    {
        // 等旧订阅退出，并让启动方先保存任务，再允许 ready 回调重入会话。
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
        var token = stop.Token;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        void Copied(string text)
        {
            if (!token.IsCancellationRequested) changes.Writer.TryWrite(text);
        }

        var sync = Task.Run(() => transport.SyncClipboardAsync(device, changes.Reader.ReadAllAsync(),
            clipboard.SetTextAsync, () => connected.TrySetResult(), token), token);
        var subscribed = false;
        try
        {
            // 连接得到对端确认后才监听本机，不回放开启前的剪贴板。
            if (await Task.WhenAny(connected.Task, sync) == connected.Task && !sync.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                clipboard.TextCopied += Copied;
                subscribed = true;
                ready();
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
            if (subscribed) clipboard.TextCopied -= Copied;
            await stop.CancelAsync();
            changes.Writer.TryComplete();
            await sync.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public Task<string?> StartScreenAsync(Action<ReadOnlyMemory<byte>> display)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (_screenStop != null && !_screenTask.IsCompleted) return _screenTask;
            _screenStop?.Dispose();
            _screenInput = null;
            _screenStop = new CancellationTokenSource();
            return _screenTask = MirrorScreenAsync(display, _screenStop, _screenTask);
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
            if (_screenStop == null) return;
            _screenInput = null;
            _screenTask = CancelAsync(_screenStop, _screenTask);
            _screenStop = null;
        }
    }

    private async Task<string?> MirrorScreenAsync(Action<ReadOnlyMemory<byte>> display,
        CancellationTokenSource stop, Task previous)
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
            await Task.Run(() => transport.MirrorScreenAsync(device, ShowFrame, token, input.Reader), token)
                .ConfigureAwait(false);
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
            // 离线和注销可能同时释放同一台设备，所有调用方都要等到两个功能退出。
            if (_shutdown != null) return new ValueTask(_shutdown);
            StopClipboard();
            StopScreen();
            _shutdown = Task.WhenAll(_clipboardTask, _screenTask);
            return new ValueTask(_shutdown);
        }
    }
}
