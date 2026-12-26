using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Devices;

internal sealed partial class WindowsTextClipboard : IContentClipboard, IDisposable
{
    private const int MaxTextBytes = ITextClipboard.MaxTextBytes;
    private const uint CfUnicodeText = 13;
    private const uint CfHDrop = 15;
    private const uint WmClipboardUpdate = 0x031D;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SubclassProc WindowProc = OnWindowMessage;

    // 第一次订阅时才向系统注册格式，注册失败只影响这次开启。
    private readonly Lazy<Formats> _formats = new(() => new Formats(), LazyThreadSafetyMode.PublicationOnly);
    private readonly DispatcherQueue _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly SemaphoreSlim _reads = new(1, 1);

    private readonly List<Subscription> _subscribers = [];
    private CancellationTokenSource? _read;
    private GCHandle _listener;
    private nint _window;
    private uint _sequence;

    public WindowsTextClipboard(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    public event Action<string>? TextCopied
    {
        add
        {
            if (value != null) AddSubscription(default, content => value(content.Text!), value);
        }
        remove
        {
            if (value != null) _subscribers.FindLast(item => item.TextHandler == value)?.Dispose();
        }
    }

    public IDisposable Subscribe(ClipboardOptions options, Action<ClipboardContent> copied) =>
        AddSubscription(options, copied, null);

    private Subscription AddSubscription(ClipboardOptions options, Action<ClipboardContent> copied,
        Action<string>? textHandler)
    {
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        if (options.Images) _ = _formats.Value.Png.Value;
        if (options.Html) _ = _formats.Value.Html.Value;
        if (_subscribers.Count == 0)
        {
            StartListening();
            _sequence = GetClipboardSequenceNumber();
        }

        // 新订阅者跳过启用前以及已经在读取、尚未分发的内容。
        var subscription = new Subscription(this, options, copied, textHandler, GetClipboardSequenceNumber());
        _subscribers.Add(subscription);
        return subscription;
    }

    private sealed class Subscription(WindowsTextClipboard owner, ClipboardOptions options,
        Action<ClipboardContent> copied, Action<string>? textHandler, uint baseline) : IDisposable
    {
        internal ClipboardOptions Options { get; } = options;
        internal Action<string>? TextHandler { get; } = textHandler;
        internal bool Accepts(uint sequence) => baseline != sequence;

        internal void Notify(uint sequence, uint rendered, ClipboardContent content)
        {
            if (baseline != sequence && baseline != rendered && owner._subscribers.Contains(this) &&
                content.For(Options) is { } allowed) copied(allowed);
        }

        public void Dispose()
        {
            if (!owner._subscribers.Remove(this)) return;
            if (owner._subscribers.Count == 0) owner.StopListening();
            else if (Options.Images && !owner._subscribers.Any(item => item.Options.Images) ||
                     Options.Html && !owner._subscribers.Any(item => item.Options.Html))
            {
                // 撤回高权限格式时，只为这次复制前已订阅的其他设备补读尚未分发的内容。
                if (owner.CancelRead() && owner._sequence == GetClipboardSequenceNumber())
                    owner.StartRead(owner._sequence);
            }
        }
    }

    public Task SetTextAsync(string text, CancellationToken cancellationToken) =>
        SetContentAsync(new ClipboardContent(text), GetClipboardSequenceNumber(), cancellationToken);

    public ClipboardWrite PrepareWrite()
    {
        // 只记序号。即使用户新复制的是禁止共享的内容，也能阻止旧请求覆盖它。
        var sequence = GetClipboardSequenceNumber();
        return (content, token) => SetContentAsync(content, sequence, token);
    }

    private async Task SetContentAsync(ClipboardContent content, uint sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        if (content.Text != null && !IsValidText(content.Text))
            throw new ArgumentException("剪贴板文本无效或超过 60 KiB。", nameof(content));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = request.Token;
        await _writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (sequence != GetClipboardSequenceNumber()) return;
            await Task.Run(() => WriteContentAsync(content, sequence, token), token).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        _subscribers.Clear();
        StopListening();
        _lifetime.Dispose();
    }

    private void StartListening()
    {
        _ = _formats.Value;
        _window = CreateMessageWindow();
        _listener = GCHandle.Alloc(this);
        if (!SetWindowSubclass(_window, WindowProc, 1, GCHandle.ToIntPtr(_listener)) ||
            !AddClipboardFormatListener(_window))
        {
            var error = new Win32Exception();
            StopListening();
            throw error;
        }
    }

    private void StopListening()
    {
        if (_window == 0) return;
        CancelRead();
        RemoveClipboardFormatListener(_window);
        RemoveWindowSubclass(_window, WindowProc, 1);
        DestroyWindow(_window);
        _window = 0;
        _listener.Free();
    }

    private static nint OnWindowMessage(nint window, uint message, nuint wParam, nint lParam,
        nuint subclassId, nint data)
    {
        if (message != WmClipboardUpdate) return DefSubclassProc(window, message, wParam, lParam);
        var clipboard = (WindowsTextClipboard)GCHandle.FromIntPtr(data).Target!;
        clipboard.OnClipboardChanged();
        return 0;
    }

    private void OnClipboardChanged()
    {
        if (_subscribers.Count == 0) return;
        var sequence = GetClipboardSequenceNumber();
        if (sequence == _sequence) return;
        _sequence = sequence;
        CancelRead();
        StartRead(sequence);
    }

    private void StartRead(uint sequence)
    {
        if (sequence == 0) return;
        var subscribers = _subscribers.Where(item => item.Accepts(sequence)).ToArray();
        if (subscribers.Length == 0) return;
        var request = new CancellationTokenSource();
        var token = request.Token;
        Volatile.Write(ref _read, request);
        _ = Task.Run(() => ReadAndNotifyAsync(sequence, subscribers, request, token), token);
    }

    private bool CancelRead()
    {
        var request = Interlocked.Exchange(ref _read, null);
        if (request == null) return false;
        request.Cancel();
        request.Dispose();
        return true;
    }

    private async Task ReadAndNotifyAsync(uint sequence, Subscription[] subscribers,
        CancellationTokenSource request, CancellationToken token)
    {
        await _reads.WaitAsync(token).ConfigureAwait(false);
        var queued = false;
        try
        {
            var options = new ClipboardOptions(subscribers.Any(item => item.Options.Images),
                subscribers.Any(item => item.Options.Html));
            if (ReadSnapshot(sequence, options, token) is not { } snapshot) return;
            var (rendered, text, html, image) = snapshot;
            if (rendered == 0 || token.IsCancellationRequested) return;
            var fragment = html == null ? null : StaticHtml(html);
            var png = image == null ? null : await EncodePngAsync(image, token);
            if (text == null && fragment == null && png == null) return;
            if (token.IsCancellationRequested) return;
            var content = new ClipboardContent(text, fragment, png);
            queued = _dispatcher.TryEnqueue(() =>
            {
                // 分发前先结束本次读取，回调内取消订阅也不会重放已送达的文本。
                if (!FinishRead() || rendered != GetClipboardSequenceNumber()) return;
                _sequence = rendered;
                foreach (var subscriber in subscribers) subscriber.Notify(sequence, rendered, content);
            });
        }
        finally
        {
            _reads.Release();
            if (!queued) FinishRead();
        }

        bool FinishRead()
        {
            if (Interlocked.CompareExchange(ref _read, null, request) != request) return false;
            request.Dispose();
            return true;
        }
    }

    private (uint Sequence, string? Text, string? Html, byte[]? Image)? ReadSnapshot(
        uint sequence, ClipboardOptions options, CancellationToken token)
    {
        if (!TryOpen(0, token)) return null;
        try
        {
            if (sequence != GetClipboardSequenceNumber() || !CanShare(token)) return null;
            var text = IsClipboardFormatAvailable(CfUnicodeText) ? ReadData(CfUnicodeText, ReadUnicodeText, token) : null;
            var html = options.Html && IsClipboardFormatAvailable(_formats.Value.Html.Value)
                ? ReadData(_formats.Value.Html.Value, ReadHtml, token) : null;
            var image = options.Images ? ReadImage(token) : null;
            // 延迟呈现可能添加保密标记或改变序号。先复核，再关剪贴板做耗时的编解码。
            if (!CanShare(token)) return null;
            return (GetClipboardSequenceNumber(), text, html, image);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private bool CanShare(CancellationToken token) =>
        !IsClipboardFormatAvailable(CfHDrop) &&
        !IsClipboardFormatAvailable(_formats.Value.Exclude) && !IsClipboardFormatAvailable(_formats.Value.Ignore) &&
        AllowsSharing(_formats.Value.Cloud, token) && AllowsSharing(_formats.Value.History, token);

    // 存在权限标记时只接受明确允许的 DWORD，标记损坏或读取失败都跳过。
    private static bool AllowsSharing(uint format, CancellationToken token) =>
        !IsClipboardFormatAvailable(format) ||
        ReadData(format, (pointer, size) => size >= sizeof(int) && Marshal.ReadInt32(pointer) == 1, token);

    private static T? ReadData<T>(uint format, Func<nint, nuint, T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var memory = GetClipboardData(format);
        token.ThrowIfCancellationRequested();
        if (memory == 0) return default;
        var pointer = GlobalLock(memory);
        if (pointer == 0) return default;
        try
        {
            return read(pointer, GlobalSize(memory));
        }
        finally
        {
            GlobalUnlock(memory);
        }
    }

    private static string? ReadUnicodeText(nint pointer, nuint size)
    {
        // 每个 UTF-16 码元至少需要一个 UTF-8 字节。多取一个码元检查终止符。
        var count = (int)Math.Min(size / sizeof(char), (nuint)(MaxTextBytes + 1));
        if (count < 2) return null;
        var buffer = new char[count];
        Marshal.Copy(pointer, buffer, 0, count);
        var length = Array.IndexOf(buffer, '\0');
        if (length <= 0) return null;
        var text = new string(buffer, 0, length);
        return IsValidText(text) ? text : null;
    }

    private static bool IsValidText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextBytes || text.Contains('\0')) return false;
        try
        {
            return Utf8.GetByteCount(text) <= MaxTextBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private async Task WriteContentAsync(ClipboardContent content, uint sequence, CancellationToken token)
    {
        if (!content.Image.IsEmpty)
        {
            if (content.Image.Length > ClipboardContent.MaxImageBytes) return;
            var image = await DecodeImageAsync(content.Image, token);
            if (image == null) return;
            using var bitmap = new ClipboardBuffer(image.Pixels, image.DibHeader());
            Publish(sequence, token, () => bitmap.Publish(CfDibV5));
            return;
        }
        var (text, html) = FormatText(content);
        if (text == null && html == null) return;
        using var plain = text == null ? null : new ClipboardBuffer(Encoding.Unicode.GetBytes(text + '\0'));
        using var rich = html == null ? null : new ClipboardBuffer(Utf8.GetBytes(html + '\0'));
        var format = rich == null ? 0u : _formats.Value.Html.Value;
        Publish(sequence, token, () =>
        {
            plain?.Publish(CfUnicodeText);
            rich?.Publish(format);
        });
    }

    private void Publish(uint sequence, CancellationToken token, Action publish)
    {
        var exclude = _formats.Value.Exclude;
        using var marker = new ClipboardBuffer(new byte[sizeof(int)]);
        // 写入需要非空的所有者窗口。由当前工作线程创建和销毁，独立于 UI 的订阅寿命。
        var owner = CreateMessageWindow();
        try
        {
            if (!TryOpen(owner, token)) throw new Win32Exception();
            try
            {
                token.ThrowIfCancellationRequested();
                // 解码或等待剪贴板期间发生了更新，不能再覆盖用户刚复制的内容。
                if (sequence != GetClipboardSequenceNumber()) return;
                CancelRead();
                token.ThrowIfCancellationRequested();
                if (!EmptyClipboard()) throw new Win32Exception();
                // 清空后须完成写入。先放排除标记，阻止本机回传和 Windows 再次同步。
                marker.Publish(exclude);
                publish();
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            DestroyWindow(owner);
        }
    }

    private static bool TryOpen(nint owner, CancellationToken token)
    {
        // OpenClipboard 到 CloseClipboard 必须在同一线程。仅在线程池短暂重试占用冲突。
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (OpenClipboard(owner)) return true;
            if (attempt == 10) return false;
            Thread.Sleep(20);
        }
    }

    private sealed class ClipboardBuffer : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ClipboardBuffer(byte[] bytes, byte[]? header = null) : base(ownsHandle: true)
        {
            const uint GmemMoveable = 0x0002;
            const uint GmemZeroInit = 0x0040;
            var offset = header?.Length ?? 0;
            SetHandle(GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)(offset + bytes.Length)));
            if (IsInvalid) throw new Win32Exception();
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new Win32Exception();
            try
            {
                if (header != null) Marshal.Copy(header, 0, pointer, offset);
                Marshal.Copy(bytes, 0, pointer + offset, bytes.Length);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }

        public void Publish(uint format)
        {
            if (SetClipboardData(format, handle) == 0) throw new Win32Exception();
            SetHandleAsInvalid(); // 成功后由 Windows 释放内存。
        }

        protected override bool ReleaseHandle() => GlobalFree(handle) == 0;
    }

    private static nint CreateMessageWindow()
    {
        nint hwndMessage = -3;
        var window = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, hwndMessage, 0, 0, 0);
        return window != 0 ? window : throw new Win32Exception();
    }

    // Windows 排除标记参考 mi-hyperconnect-lite b3bfcd0 (MIT)，crates/app/src/daemon.rs 的 win_clip。
    private sealed class Formats
    {
        internal uint Exclude { get; } = RegisterFormat("ExcludeClipboardContentFromMonitorProcessing");
        internal uint Ignore { get; } = RegisterFormat("Clipboard Viewer Ignore");
        internal uint History { get; } = RegisterFormat("CanIncludeInClipboardHistory");
        internal uint Cloud { get; } = RegisterFormat("CanUploadToCloudClipboard");
        internal Lazy<uint> Png { get; } = new(() => RegisterFormat("PNG"));
        internal Lazy<uint> Html { get; } = new(() => RegisterFormat("HTML Format"));
    }

    private static uint RegisterFormat(string name)
    {
        var format = RegisterClipboardFormat(name);
        return format != 0 ? format : throw new Win32Exception();
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam,
        nuint subclassId, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? windowName,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nint data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(nint window);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(nint window);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);
}
