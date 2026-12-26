namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private ClipboardOptions _clipboardOptions;
    private ClipboardOutbox? _clipboardOutbox;

    public bool CanSendClipboardText
    {
        get { lock (_gate) return _clipboardOutbox?.IsReady == true; }
    }

    public Task<ClipboardTextResult> SendClipboardTextAsync(string text, IProgress<ClipboardTextProgress>? progress,
        CancellationToken cancellationToken) => SendClipboardTextAsync(text, progress, cancellationToken, out _);

    public Task<ClipboardTextResult> SendClipboardTextAsync(string text, IProgress<ClipboardTextProgress>? progress,
        CancellationToken cancellationToken, out ClipboardTextSend? queued)
    {
        queued = null;
        if (ClipboardTextSend.ValidationError(text) != null) return Task.FromResult(ClipboardTextResult.InvalidText);
        lock (_gate)
            return _clipboardOutbox?.SendAsync(text, progress, cancellationToken, out queued)
                ?? Task.FromResult(ClipboardTextResult.NotReady);
    }

    /// <summary>选项改变时先撤销旧授权，等旧订阅和内容通道完全退出，再重新连接。</summary>
    public Task<string?> StartClipboardAsync(Action ready, ClipboardOptions options)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (_clipboardStop != null && !_clipboardTask.IsCompleted)
            {
                if (_clipboardOptions == options) return _clipboardTask;
                StopClipboard();
            }
            _clipboardOptions = options;
            _clipboardStop?.Dispose();
            _clipboardStop = new CancellationTokenSource();
            return _clipboardTask = SyncClipboardAsync(ready, _clipboardStop, _clipboardTask);
        }
    }
}
