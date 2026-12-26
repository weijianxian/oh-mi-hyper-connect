using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    private const string LocalRingDescription = "允许这台手机让电脑播放系统提示音，最长 30 秒";
    private Task _localRingWork = Task.CompletedTask;
    private int _localRingRevision;
    private ILocalRingAudio? _localRingAudio;
    private Action<string, bool>? _rememberLocalRing;
    private bool _localRingEnabled;

    [ObservableProperty]
    public partial string LocalRingStatus { get; private set; } = LocalRingDescription;

    [ObservableProperty]
    public partial bool IsLocalRinging { get; private set; }

    public bool CanToggleLocalRing => !_disposed && _localRingAudio != null;

    public bool LocalRingEnabled
    {
        get => _localRingEnabled;
        set
        {
            if (!CanToggleLocalRing || !SetProperty(ref _localRingEnabled, value)) return;
            DiagnosticLog.Info("LocalRing", value ? "用户开启反向查找。" : "用户关闭反向查找。");
            session.StopLocalRingListener();
            _rememberLocalRing?.Invoke(Device.StableId, value);
            _localRingWork = ListenForLocalRingAsync(_localRingWork, ++_localRingRevision);
        }
    }

    // 在新设备卡交给视图前调用。旧缓存没有该项时由调用方传入 false。
    internal void RestoreLocalRing(bool enabled, Task previousSession, ILocalRingAudio audio,
        Action<string, bool> remember)
    {
        _localRingAudio = audio;
        _rememberLocalRing = remember;
        _localRingEnabled = enabled;
        _localRingWork = previousSession;
        if (enabled) _localRingWork = ListenForLocalRingAsync(previousSession, ++_localRingRevision);
    }

    internal void RetryLocalRing()
    {
        if (!_disposed && LocalRingEnabled && _localRingWork.IsCompleted)
            _localRingWork = ListenForLocalRingAsync(_localRingWork, ++_localRingRevision);
    }

    // 托盘也直接通知会话，避免界面尚未收到首个响铃状态时无法停止。
    internal void StopLocalRing()
    {
        if (!_disposed) session.StopLocalRing();
    }

    private async Task ListenForLocalRingAsync(Task previous, int revision)
    {
        bool Current() => !_disposed && revision == _localRingRevision;
        IsLocalRinging = false;
        LocalRingStatus = LocalRingEnabled ? "正在连接手机…" : "正在关闭查找服务…";
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (!Current()) return;
        if (!LocalRingEnabled || _localRingAudio == null)
        {
            LocalRingStatus = LocalRingDescription;
            return;
        }

        var progress = new Progress<LocalRingState>(state =>
        {
            if (!Current()) return;
            IsLocalRinging = state == LocalRingState.Ringing;
            DiagnosticLog.Info("LocalRing", $"反向查找状态：{state}。");
            LocalRingStatus = state switch
            {
                LocalRingState.Listening => "可从这台手机发起查找，最长响铃 30 秒",
                LocalRingState.Ringing => "这台电脑正在响铃",
                LocalRingState.StoppedByPhone => "手机已停止本机响铃",
                LocalRingState.StoppedByUser => "已在电脑上停止响铃",
                LocalRingState.TimedOut => "已响铃 30 秒，自动停止",
                LocalRingState.Interrupted => "查找连接中断，已停止响铃",
                LocalRingState.AudioFailed => "无法播放系统提示音，请检查声音设置或稍后重试",
                _ => LocalRingDescription
            };
        });
        var error = await session.StartLocalRingListenerAsync(_localRingAudio, progress);
        if (!Current()) return;
        if (error == null) DiagnosticLog.Info("LocalRing", "反向查找监听已停止。");
        else DiagnosticLog.Warning("LocalRing", "反向查找失败。");
        _localRingRevision++;
        IsLocalRinging = false;
        LocalRingStatus = error ?? "查找服务已停止，请刷新设备。";
    }
}
