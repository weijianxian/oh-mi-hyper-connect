using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal enum ScreenPhase { Idle, Connecting, Playing, Stopping }

[WinRT.GeneratedBindableCustomProperty([
    nameof(DeviceName), nameof(ClipboardEnabled), nameof(ClipboardStatus), nameof(CanToggleClipboard),
    nameof(NotificationsEnabled), nameof(NotificationStatus), nameof(CanToggleNotifications),
    nameof(RingStatus), nameof(CanStartRing), nameof(CanStopRing),
    nameof(LocalRingEnabled), nameof(LocalRingStatus), nameof(CanToggleLocalRing), nameof(IsLocalRinging),
    nameof(CameraStatus), nameof(CameraAction), nameof(CanToggleCamera),
    nameof(RelayStatus), nameof(RemoteFileStatus),
    nameof(ScreenStatus), nameof(ScreenAction), nameof(CanToggleScreen), nameof(IsScreenConnecting)
], [])]
public sealed partial class DeviceViewModel(TransferDevice device, DeviceSession session,
    FileSendViewModel sender, Action<string, bool> rememberClipboard,
    Action<string, bool, IReadOnlyList<string>> rememberNotifications,
    Action<string, ClipboardOptions>? rememberClipboardFormats = null)
    : ObservableObject, IAsyncDisposable
{
    private Task _screenListener = Task.CompletedTask;
    private Task _screenWork = Task.CompletedTask;
    private string? _screenError;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceName))]
    public partial TransferDevice Device { get; internal set; } = device;

    public string DeviceName => Device.Name;
    internal FileSendViewModel Sender { get; } = sender;

    internal Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(CancellationToken token) =>
        session.GetRecentAppsAsync(token);

    internal Task<DevicePower?> GetDevicePowerAsync(CancellationToken token) =>
        session.GetDevicePowerAsync(token);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleScreen), nameof(IsScreenConnecting), nameof(ScreenAction), nameof(ScreenStatus))]
    internal partial ScreenPhase Screen { get; private set; }

    public bool CanToggleScreen => !_disposed && Screen != ScreenPhase.Stopping && Camera == CameraPhase.Idle;
    internal bool CanStartScreen => CanToggleScreen && Screen == ScreenPhase.Idle;
    public bool IsScreenConnecting => Screen == ScreenPhase.Connecting;

    public string ScreenAction => Screen switch
    {
        ScreenPhase.Connecting => "取消",
        ScreenPhase.Playing or ScreenPhase.Stopping => "结束投屏",
        _ => _screenError == null ? "开始投屏" : "重试"
    };

    public string ScreenStatus => Screen switch
    {
        ScreenPhase.Connecting => "正在连接，请留意手机上的确认提示",
        ScreenPhase.Playing => "正在投屏",
        ScreenPhase.Stopping => "正在结束…",
        _ when Camera != CameraPhase.Idle => "结束相机预览后可投屏",
        _ => _screenError ?? "在电脑上查看和控制手机"
    };

    internal void ListenForScreen(Task previousSession, Func<ScreenInvitation, CancellationToken, Task<bool>> offer)
    {
        _screenListener = ListenAsync();

        async Task ListenAsync()
        {
            await previousSession.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                ConfigureAwaitOptions.SuppressThrowing);
            if (!_disposed) await session.ListenForScreenAsync(offer).ConfigureAwait(false);
        }
    }

    internal bool TryStartScreen(Action<ReadOnlyMemory<byte>> display, Func<bool> needsKeyFrame,
        ScreenInvitation? invitation)
    {
        if (!CanStartScreen) return false;
        DiagnosticLog.Info("Screen", invitation == null ? "开始主动投屏。" : "接受手机投屏请求。");
        _screenError = null;
        Screen = ScreenPhase.Connecting;
        _screenWork = MirrorAsync(display, needsKeyFrame, invitation);
        // 手机端等本次回调返回后才应答。这里只检查同步启动结果。
        return Screen is ScreenPhase.Connecting or ScreenPhase.Playing;
    }

    private async Task MirrorAsync(Action<ReadOnlyMemory<byte>> display, Func<bool> needsKeyFrame,
        ScreenInvitation? invitation)
    {
        var started = Environment.TickCount64;
        string? error;
        try
        {
            error = await session.StartScreenAsync(display, needsKeyFrame, invitation);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Exception("Screen", "投屏任务异常", exception);
            error = "无法连接手机，请重新投屏。";
        }
        if (IsScreenConnecting && error == null)
            error = "手机已结束投屏，请重新连接。";
        _screenError ??= error;
        Screen = ScreenPhase.Idle;
        var elapsed = Environment.TickCount64 - started;
        if (error == null) DiagnosticLog.Info("Screen", $"投屏已结束，持续 {elapsed} ms。");
        else DiagnosticLog.Warning("Screen", $"投屏失败，持续 {elapsed} ms。");
    }

    internal void ScreenPlaying()
    {
        if (!IsScreenConnecting) return;
        Screen = ScreenPhase.Playing;
        DiagnosticLog.Info("Screen", "投屏画面已开始。");
    }

    internal bool SendScreenInput(ScreenInput input) =>
        !_disposed && Screen == ScreenPhase.Playing && session.TrySendScreenInput(input);

    internal void ScreenFailed(string message)
    {
        DiagnosticLog.Warning("Screen", $"投屏画面失败，阶段={Screen}。");
        _screenError = message;
        if (Screen == ScreenPhase.Idle)
        {
            OnPropertyChanged(nameof(ScreenAction));
            OnPropertyChanged(nameof(ScreenStatus));
            return;
        }
        StopScreen();
    }

    internal void StopScreen()
    {
        if (Screen is not (ScreenPhase.Connecting or ScreenPhase.Playing)) return;
        DiagnosticLog.Info("Screen", "用户结束投屏。");
        Screen = ScreenPhase.Stopping;
        session.StopScreen();
    }

    internal bool IsCurrentDevice(MainViewModel owner) =>
        !_disposed && owner.IsSignedIn && !owner.IsChangingAccount && owner.CurrentDevice == this;

    public async ValueTask DisposeAsync()
    {
        DiagnosticLog.Info("Device", "释放设备会话。");
        _disposed = true;
        DismissRelay();
        DismissDeviceStatus();
        OnPropertyChanged(nameof(CanBrowseRemoteFiles));
        CanToggleClipboard = false;
        CanStartRing = CanStopRing = false;
        IsLocalRinging = false;
        OnPropertyChanged(nameof(CanToggleLocalRing));
        OnPropertyChanged(nameof(CanToggleNotifications));
        OnPropertyChanged(nameof(CanToggleScreen));
        OnPropertyChanged(nameof(CanToggleCamera));
        StopScreen();
        StopCamera();
        await session.DisposeAsync();
        await Task.WhenAll(_clipboardWork, _notificationWork, _screenListener, _screenWork, _cameraWork,
            _ringWork, _localRingWork);
    }
}
