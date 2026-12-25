using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Devices;

internal sealed class WindowsTextClipboard : ITextClipboard, IDisposable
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

    private readonly List<(Action<string> Handler, uint Baseline)> _subscribers = [];
    private CancellationTokenSource? _read;
    private GCHandle _listener;
    private nint _window;
    private uint _sequence;

    public WindowsTextClipboard(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    public event Action<string>? TextCopied
    {
        add
        {
            ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
            if (value == null) return;
            bool first = _subscribers.Count == 0;
            if (first) StartListening();

            // 参考 HyperClix 37d8b46 (MIT)，crates/hyperclixd/src/clipboard/native.rs 的启用与回声处理。
            // 新订阅者也要跳过已在读取、尚未分发的内容。
            var baseline = GetClipboardSequenceNumber();
            if (first) _sequence = baseline;
            _subscribers.Add((value, baseline));
        }
        remove
        {
            int index = _subscribers.FindLastIndex(item => item.Handler == value);
            if (index < 0) return;
            _subscribers.RemoveAt(index);
            if (_subscribers.Count == 0) StopListening();
        }
    }

    public async Task SetTextAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        if (!IsValidText(text))
        {
            throw new ArgumentException("剪贴板文本无效或超过 60 KiB。", nameof(text));
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = request.Token;
        await _writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CancelRead();
            await Task.Run(() => WriteText(text, token), token).ConfigureAwait(false);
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
        if (sequence == 0) return;

        var request = new CancellationTokenSource();
        var token = request.Token;
        Volatile.Write(ref _read, request);
        _ = Task.Run(() => ReadAndNotify(sequence, token), token);
    }

    private void CancelRead()
    {
        var request = Interlocked.Exchange(ref _read, null);
        request?.Cancel();
        request?.Dispose();
    }

    private void ReadAndNotify(uint sequence, CancellationToken token)
    {
        if (!TryOpen(0, token)) return;
        string? text;
        uint renderedSequence;
        try
        {
            if (token.IsCancellationRequested || sequence != GetClipboardSequenceNumber()) return;
            if (!CanShareText(token)) return;

            text = ReadData(CfUnicodeText, ReadUnicodeText, token);
            // 延迟呈现可能改变序号。在关闭剪贴板之前取得实际读到的版本。
            renderedSequence = GetClipboardSequenceNumber();
            if (renderedSequence != sequence && !CanShareText(token)) return;
        }
        finally
        {
            CloseClipboard();
        }

        if (text == null || renderedSequence == 0 || token.IsCancellationRequested) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || renderedSequence != GetClipboardSequenceNumber()) return;
            _sequence = renderedSequence;
            foreach (var (handler, baseline) in _subscribers.ToArray())
            {
                if (baseline != sequence && baseline != renderedSequence) handler(text);
            }
        });
    }

    private bool CanShareText(CancellationToken token) =>
        IsClipboardFormatAvailable(CfUnicodeText) && !IsClipboardFormatAvailable(CfHDrop) &&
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

    private void WriteText(string text, CancellationToken token)
    {
        var exclude = _formats.Value.Exclude;
        using var marker = new ClipboardBuffer(new byte[sizeof(int)]);
        using var content = new ClipboardBuffer(Encoding.Unicode.GetBytes(text + '\0'));
        // 写入需要非空的所有者窗口。由当前工作线程创建和销毁，独立于 UI 的订阅寿命。
        var owner = CreateMessageWindow();
        try
        {
            if (!TryOpen(owner, token)) throw new Win32Exception();
            try
            {
                token.ThrowIfCancellationRequested();
                if (!EmptyClipboard()) throw new Win32Exception();
                // 清空后须完成写入。先放排除标记，阻止本机回传和 Windows 再次同步。
                marker.Publish(exclude);
                content.Publish(CfUnicodeText);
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
        public ClipboardBuffer(byte[] bytes) : base(ownsHandle: true)
        {
            const uint GmemMoveable = 0x0002;
            const uint GmemZeroInit = 0x0040;
            SetHandle(GlobalAlloc(GmemMoveable | GmemZeroInit, (nuint)bytes.Length));
            if (IsInvalid) throw new Win32Exception();
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new Win32Exception();
            try
            {
                Marshal.Copy(bytes, 0, pointer, bytes.Length);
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
