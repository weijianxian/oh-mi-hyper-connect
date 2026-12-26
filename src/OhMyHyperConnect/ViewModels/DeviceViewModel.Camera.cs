using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal enum CameraPhase { Idle, Connecting, Authorizing, Starting, Playing, Switching, ChangingResolution, Stopping }

public sealed partial class DeviceViewModel
{
    private Task _cameraWork = Task.CompletedTask;
    private string? _cameraError;
    private int _cameraRevision;
    private (int Width, int Height) _cameraSize;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraStatus), nameof(CameraAction), nameof(CanToggleCamera), nameof(CanToggleScreen))]
    [NotifyPropertyChangedFor(nameof(ScreenStatus))]
    internal partial CameraPhase Camera { get; private set; }

    internal CameraSelection SelectedCamera { get; private set; }
    internal bool CanSelectCameraResolution => session.CanSelectCameraResolution;
    public bool CanToggleCamera => !_disposed && Screen == ScreenPhase.Idle && Camera != CameraPhase.Stopping;

    partial void OnScreenChanged(ScreenPhase value)
    {
        OnPropertyChanged(nameof(CanToggleCamera));
        OnPropertyChanged(nameof(CameraStatus));
    }

    public string CameraAction => Camera switch
    {
        CameraPhase.Idle => _cameraError == null ? "打开相机" : "重试",
        CameraPhase.Playing or CameraPhase.Stopping => "结束预览",
        _ => "取消"
    };

    public string CameraStatus => Camera switch
    {
        CameraPhase.Connecting => "正在连接手机相机…",
        CameraPhase.Authorizing => "正在请求相机权限，请留意手机上的确认提示",
        CameraPhase.Starting => "正在等待相机画面…",
        CameraPhase.Switching => "正在切换镜头…",
        CameraPhase.ChangingResolution => $"正在切换到 {SelectedCamera.Size.Height}p…",
        CameraPhase.Playing => PlayingStatus(),
        CameraPhase.Stopping => "正在关闭手机相机…",
        _ => _cameraError ?? (Screen == ScreenPhase.Idle ? "在独立窗口预览手机前后镜头" : "结束投屏后可使用")
    };

    private string PlayingStatus()
    {
        var lens = SelectedCamera.Lens == CameraLens.Rear ? "后置镜头" : "前置镜头";
        return _cameraSize == SelectedCamera.Size
            ? $"正在预览{lens} · {_cameraSize.Height}p"
            : $"手机未采用 {SelectedCamera.Size.Height}p，{lens}实际为 {_cameraSize.Width} × {_cameraSize.Height}。";
    }

    // 同一手机换地址后，要等旧连接的 close 和硬件解绑结束，避免旧回执影响新预览。
    internal void SetPreviousCameraSession(Task previousSession) => _cameraWork = previousSession;

    internal void StartCamera(Action<CameraSelection, CameraFrame> display, Func<CameraSelection, bool> needsKeyFrame)
    {
        if (!CanToggleCamera || Camera != CameraPhase.Idle) return;
        DiagnosticLog.Info("Camera", "开始相机预览。");
        SelectedCamera = new CameraSelection(CameraLens.Rear);
        _cameraError = null;
        Camera = CameraPhase.Connecting;
        _cameraWork = PreviewCameraAsync(_cameraWork, ++_cameraRevision, display, needsKeyFrame);
    }

    private async Task PreviewCameraAsync(Task previous, int revision, Action<CameraSelection, CameraFrame> display,
        Func<CameraSelection, bool> needsKeyFrame)
    {
        var progress = new Progress<CameraProgress>(update =>
        {
            if (_disposed || revision != _cameraRevision || SelectedCamera.Lens != update.Lens ||
                SelectedCamera.Resolution != update.Resolution ||
                Camera is CameraPhase.Idle or CameraPhase.Playing or CameraPhase.Stopping) return;
            Camera = update.Stage == CameraStage.Authorizing ? CameraPhase.Authorizing : CameraPhase.Starting;
        });
        try
        {
            await previous;
            if (_disposed || Camera != CameraPhase.Connecting) return;
            var error = await session.StartCameraWithResolutionAsync(progress, display, needsKeyFrame);
            if (error != null) _cameraError = error;
            if (error == null) DiagnosticLog.Info("Camera", "相机预览任务已结束。");
            else DiagnosticLog.Warning("Camera", $"相机预览失败，阶段={Camera}。");
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Camera", "相机预览异常", error);
            _cameraError = "无法连接手机相机，请刷新设备后重试。";
        }
        finally
        {
            _cameraRevision++;
            Camera = CameraPhase.Idle;
        }
    }

    internal void SwitchCamera(CameraSelection selection)
    {
        if (_disposed || Camera != CameraPhase.Playing || selection == SelectedCamera) return;
        DiagnosticLog.Info("Camera", $"切换相机：{selection.Lens} {selection.Resolution}。");
        var changeLens = selection.Lens != SelectedCamera.Lens;
        SelectedCamera = selection;
        Camera = changeLens ? CameraPhase.Switching : CameraPhase.ChangingResolution;
        if (!session.TrySwitchCamera(selection.Lens, selection.Resolution))
            CameraFailed(changeLens ? "切换镜头失败，请重新打开手机相机。" : "切换分辨率失败，请重新打开手机相机。");
    }

    internal void CameraPlaying((int Width, int Height) size)
    {
        if (Camera is CameraPhase.Idle or CameraPhase.Stopping) return;
        _cameraSize = size;
        Camera = CameraPhase.Playing;
        DiagnosticLog.Info("Camera", $"相机画面已开始：{size.Width}×{size.Height}。");
    }

    internal void CameraFailed(string message)
    {
        DiagnosticLog.Warning("Camera", $"相机失败，阶段={Camera}。");
        _cameraError = message;
        if (Camera == CameraPhase.Idle)
        {
            OnPropertyChanged(nameof(CameraStatus));
            OnPropertyChanged(nameof(CameraAction));
        }
        else StopCamera();
    }

    internal void StopCamera()
    {
        if (Camera is CameraPhase.Idle or CameraPhase.Stopping) return;
        DiagnosticLog.Info("Camera", "结束相机预览。");
        session.StopCamera();
        Camera = CameraPhase.Stopping;
    }
}
