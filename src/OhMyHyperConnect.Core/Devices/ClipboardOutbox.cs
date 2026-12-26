using System.Text;
using System.Threading.Channels;

namespace OhMyHyperConnect.Core.Devices;

public enum ClipboardTextProgress { Sending, Announced, AnnouncedWithText }

public enum ClipboardTextResult
{
    NotReady, InvalidText, QueueFull, Cancelled, Disconnected, TimedOut,
    AnnounceFailed, ReplyFailed, Supplied, Expired, Replaced
}

/// <summary>只属于一次剪贴板订阅。原有枚举仍只交付系统复制，支持手动发送的适配器在 ready 前接入独立队列。</summary>
public sealed class ClipboardOutbox : IAsyncEnumerable<ClipboardContent>
{
    public const int Capacity = 3;
    private readonly IAsyncEnumerable<ClipboardContent> _copies;
    private readonly CancellationToken _lifetime;
    private readonly Channel<ClipboardTextSend> _manual = Channel.CreateBounded<ClipboardTextSend>(
        new BoundedChannelOptions(Capacity) { SingleReader = true });
    private CancellationToken _connection = new(canceled: true);

    internal ClipboardOutbox(IAsyncEnumerable<ClipboardContent> copies, CancellationToken lifetime)
    {
        _copies = copies;
        _lifetime = lifetime;
    }

    public IAsyncEnumerator<ClipboardContent> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        _copies.GetAsyncEnumerator(cancellationToken);

    public ChannelReader<ClipboardTextSend> OpenManualQueue(CancellationToken connection)
    {
        _connection = connection;
        return _manual.Reader;
    }

    internal bool IsReady => !_lifetime.IsCancellationRequested && !_connection.IsCancellationRequested;

    internal Task<ClipboardTextResult> SendAsync(string text, IProgress<ClipboardTextProgress>? progress,
        CancellationToken cancellationToken) => SendAsync(text, progress, cancellationToken, out _);

    internal Task<ClipboardTextResult> SendAsync(string text, IProgress<ClipboardTextProgress>? progress,
        CancellationToken cancellationToken, out ClipboardTextSend? queued)
    {
        queued = null;
        if (!IsReady) return Task.FromResult(ClipboardTextResult.NotReady);
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(ClipboardTextResult.Cancelled);
        var send = new ClipboardTextSend(text, progress, cancellationToken);
        if (!_manual.Writer.TryWrite(send)) return Task.FromResult(ClipboardTextResult.QueueFull);
        queued = send;
        return send.WaitAsync(_lifetime, _connection);
    }
}

/// <summary>正文只保留到适配器取走或排队结束。通告完成和手机请求全文是两个独立事件。</summary>
public sealed class ClipboardTextSend
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<ClipboardTextResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IProgress<ClipboardTextProgress>? _progress;
    private ClipboardTextProgress? _stage;
    private string? _text;

    internal ClipboardTextSend(string text, IProgress<ClipboardTextProgress>? progress, CancellationToken token)
    {
        _text = text;
        _progress = progress;
        CancellationToken = token;
    }

    public CancellationToken CancellationToken { get; }
    public ClipboardTextProgress? Stage { get { lock (_gate) return _stage; } }
    public bool IsAnnounced => Stage is ClipboardTextProgress.Announced or ClipboardTextProgress.AnnouncedWithText;

    internal async Task<ClipboardTextResult> WaitAsync(CancellationToken lifetime, CancellationToken connection)
    {
        using var stopped = lifetime.Register(() => Complete(ClipboardTextResult.Cancelled));
        using var cancelled = CancellationToken.Register(() => Complete(ClipboardTextResult.Cancelled));
        using var disconnected = connection.Register(() => Complete(lifetime.IsCancellationRequested
            ? ClipboardTextResult.Cancelled : ClipboardTextResult.Disconnected));
        return await _completion.Task.ConfigureAwait(false);
    }

    public static string? ValidationError(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "请输入要发送的文本。";
        if (text.Contains('\0')) return "文本含有空字符，请删除后再发送。";
        try
        {
            return text.Length > ITextClipboard.MaxTextBytes || Utf8.GetByteCount(text) > ITextClipboard.MaxTextBytes
                ? "文本超过 60 KiB，请缩短后再发送。" : null;
        }
        catch (EncoderFallbackException) { return "文本含有无效字符，请修改后再发送。"; }
    }

    public string? TakeText()
    {
        IProgress<ClipboardTextProgress>? progress;
        string? text;
        lock (_gate)
        {
            if (_text == null || CancellationToken.IsCancellationRequested) return null;
            text = _text;
            _text = null;
            _stage = ClipboardTextProgress.Sending;
            progress = _progress;
        }
        progress?.Report(ClipboardTextProgress.Sending);
        return text;
    }

    public void Announced(bool includesText)
    {
        var stage = includesText ? ClipboardTextProgress.AnnouncedWithText : ClipboardTextProgress.Announced;
        IProgress<ClipboardTextProgress>? progress;
        lock (_gate)
        {
            if (_completion.Task.IsCompleted || IsAnnounced) return;
            _stage = stage;
            progress = _progress;
        }
        progress?.Report(stage);
    }

    // 切换设备与通告完成在同一把锁下决定先后。调用方领取成功后在锁外取消传输令牌。
    public bool TryCancelPending()
    {
        lock (_gate)
        {
            if (_completion.Task.IsCompleted || IsAnnounced) return false;
            Finish(ClipboardTextResult.Cancelled);
            return true;
        }
    }

    public void Complete(ClipboardTextResult result)
    {
        lock (_gate) Finish(result);
    }

    private void Finish(ClipboardTextResult result)
    {
        _text = null;
        _progress = null;
        _completion.TrySetResult(result);
    }
}
