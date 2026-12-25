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
            // 离线和注销可能同时释放同一台设备，所有调用方都要等到同步结束。
            if (_shutdown != null) return new ValueTask(_shutdown);
            StopClipboard();
            _shutdown = _clipboardTask;
            return new ValueTask(_shutdown);
        }
    }
}
