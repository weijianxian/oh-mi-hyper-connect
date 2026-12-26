using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    private bool _clipboardEnabled;
    private int _clipboardRevision;
    private Task _clipboardWork = Task.CompletedTask;
    private readonly List<ClipboardSendViewModel> _clipboardSends = [];
    private int _clipboardSendNumber;

    [ObservableProperty]
    public partial string ClipboardStatus { get; private set; } = "同步新复制的文本";

    [ObservableProperty]
    public partial bool CanToggleClipboard { get; private set; } = true;

    [ObservableProperty]
    internal partial bool ClipboardReady { get; private set; }

    internal ClipboardOptions ClipboardFormats { get; private set; }
    internal bool CanSendClipboardText => !_disposed && ClipboardEnabled && ClipboardReady && session.CanSendClipboardText;
    internal IReadOnlyList<ClipboardSendViewModel> ClipboardSends => _clipboardSends;

    internal string? QueueClipboardText(MainViewModel owner, string text)
    {
        if (!IsCurrentDevice(owner) || !CanSendClipboardText) return "请先连接这台设备的剪贴板。";
        if (ClipboardTextSend.ValidationError(text) is { } error) return error;
        if (_clipboardSends.Count(item => item.IsActive && !item.Announced) >= ClipboardOutbox.Capacity)
            return "发送队列已满，请稍后重试。";

        // 连接可能正好撤销，或队列里还有待丢弃的取消项。入队被拒时保留输入框里的草稿。
        var next = new ClipboardSendViewModel(_clipboardSendNumber + 1);
        if (next.Start(session, text) is { } failure) return failure;
        _clipboardSendNumber = next.Number;
        while (_clipboardSends.Count >= ClipboardOutbox.Capacity &&
            _clipboardSends.Find(item => !item.IsActive) is { } finished)
            _clipboardSends.Remove(finished);
        _clipboardSends.Add(next);
        OnPropertyChanged(nameof(ClipboardSends));
        DiagnosticLog.Info("Clipboard", $"手动文本已排队，第 {next.Number} 条。");
        return null;
    }

    internal void CancelPendingClipboardText()
    {
        foreach (var item in _clipboardSends) item.CancelPending();
    }

    private string ClipboardDescription => ClipboardFormats switch
    {
        { Images: true, Html: true } => "文本、图片和富文本",
        { Images: true } => "文本和图片",
        { Html: true } => "文本和富文本",
        _ => "文本"
    };

    public bool ClipboardEnabled
    {
        get => _clipboardEnabled;
        set
        {
            if (_disposed || !SetProperty(ref _clipboardEnabled, value)) return;
            DiagnosticLog.Info("Clipboard", value ? "用户开启剪贴板同步。" : "用户关闭剪贴板同步。");
            rememberClipboard(Device.StableId, value);
            RestartClipboard();
        }
    }

    internal void RestoreClipboard(RememberedDevice? remembered, Task previousSession)
    {
        _clipboardWork = previousSession;
        ClipboardFormats = remembered?.ClipboardFormats ?? default;
        _clipboardEnabled = remembered?.ClipboardEnabled == true;
        if (_clipboardEnabled) RestartClipboard();
        else ClipboardStatus = $"同步新复制的{ClipboardDescription}";
    }

    internal void SetClipboardFormats(ClipboardOptions formats)
    {
        if (_disposed || ClipboardFormats == formats) return;
        ClipboardFormats = formats;
        rememberClipboardFormats?.Invoke(Device.StableId, formats);
        RestartClipboard();
    }

    internal void RetryClipboard()
    {
        if (!_disposed && ClipboardEnabled && _clipboardWork.IsCompleted) RestartClipboard();
    }

    private void RestartClipboard()
    {
        // 先撤回旧订阅。连续改选或设备换地址时，只有最后一次选择可以重新开始同步。
        var revision = ++_clipboardRevision;
        DiagnosticLog.Info("Clipboard", $"重启剪贴板同步，第 {revision} 次。");
        ClipboardReady = false;
        session.StopClipboard();
        _clipboardWork = SyncClipboardAsync(_clipboardWork, revision);
    }

    private async Task SyncClipboardAsync(Task previous, int revision)
    {
        bool IsCurrent() => !_disposed && revision == _clipboardRevision;
        DiagnosticLog.Info("Clipboard", $"等待旧剪贴板任务退出，第 {revision} 次。");
        if (ClipboardEnabled) ClipboardStatus = "正在连接…";
        else if (!previous.IsCompleted) ClipboardStatus = "正在停止…";
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (!IsCurrent()) return;
        if (!ClipboardEnabled)
        {
            ClipboardStatus = $"同步新复制的{ClipboardDescription}";
            return;
        }

        _clipboardSends.Clear();
        _clipboardSendNumber = 0;
        OnPropertyChanged(nameof(ClipboardSends));
        var error = await session.StartClipboardAsync(() =>
        {
            if (!IsCurrent()) return;
            DiagnosticLog.Info("Clipboard", "剪贴板同步已就绪。");
            ClipboardReady = true;
            ClipboardStatus = $"正在双向同步{ClipboardDescription}";
        }, ClipboardFormats);
        if (IsCurrent())
        {
            ClipboardReady = false;
            ClipboardStatus = error ?? "同步已停止，请刷新设备重试。";
            if (error == null) DiagnosticLog.Info("Clipboard", "剪贴板同步已停止。");
            else DiagnosticLog.Warning("Clipboard", "剪贴板同步失败。");
        }
        await Task.WhenAll(_clipboardSends.Select(item => item.Completion));
    }
}

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class ClipboardSendViewModel(int number) : ObservableObject
{
    private readonly CancellationTokenSource _stop = new();
    private ClipboardTextSend? _send;

    internal int Number { get; } = number;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool Announced => _send?.IsAnnounced == true;

    [ObservableProperty]
    public partial string Status { get; private set; } = "正在排队…";

    [ObservableProperty]
    public partial string CancelLabel { get; private set; } = "取消";

    [ObservableProperty]
    public partial bool IsActive { get; private set; } = true;

    internal string? Start(DeviceSession session, string text)
    {
        var progress = new Progress<ClipboardTextProgress>(stage =>
        {
            if (!IsActive || _stop.IsCancellationRequested || _send?.Stage != stage) return;
            if (Announced) CancelLabel = "停止提供";
            Status = stage switch
            {
                ClipboardTextProgress.Sending => "正在发送通告…",
                ClipboardTextProgress.AnnouncedWithText => "已发通告，内含全文。手机可直接取用。",
                _ => "已发通告，等待手机取用…"
            };
        });
        var work = session.SendClipboardTextAsync(text, progress, _stop.Token, out _send);
        Completion = ObserveAsync(work);
        return work.IsCompletedSuccessfully && work.Result is ClipboardTextResult.NotReady or
            ClipboardTextResult.QueueFull or ClipboardTextResult.InvalidText ? Status : null;
    }

    internal void Cancel()
    {
        if (IsActive) _stop.Cancel();
    }

    internal void CancelPending()
    {
        if (IsActive && _send?.TryCancelPending() == true) _stop.Cancel();
    }

    private async Task ObserveAsync(Task<ClipboardTextResult> work)
    {
        try
        {
            var result = await work;
            DiagnosticLog.Info("Clipboard", $"手动文本完成：第 {Number} 条，{result}。");
            Status = result switch
            {
                ClipboardTextResult.Supplied => "手机已请求全文，已发送应答。",
                ClipboardTextResult.Cancelled when Announced => "已停止提供全文，已发出的内容无法撤回。",
                ClipboardTextResult.Cancelled when _send?.Stage == ClipboardTextProgress.Sending => "已取消发送，通告可能已发出。",
                ClipboardTextResult.Cancelled => "已取消发送。",
                ClipboardTextResult.Expired when _send?.Stage == ClipboardTextProgress.AnnouncedWithText =>
                    "已发含全文的通告，未收到额外取用请求。",
                ClipboardTextResult.Expired => "通告已过期，手机未请求全文。",
                ClipboardTextResult.Replaced => "通告已被新内容替换。",
                ClipboardTextResult.TimedOut => "发送超时，无法确认通告是否发出。",
                ClipboardTextResult.ReplyFailed => "手机已请求全文，应答失败，请重发。",
                ClipboardTextResult.QueueFull => "发送队列已满，请稍后重试。",
                ClipboardTextResult.InvalidText => "文本无效或超过 60 KiB。",
                ClipboardTextResult.NotReady or ClipboardTextResult.Disconnected => "剪贴板连接已断开，请重新连接。",
                _ => "发送通告失败，请检查连接后重试。"
            };
        }
        finally
        {
            IsActive = false;
            _send = null;
            _stop.Dispose();
        }
    }
}
