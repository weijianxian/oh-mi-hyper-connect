using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    private Task _ringWork = Task.CompletedTask;
    private int _ringRevision;

    [ObservableProperty]
    public partial string RingStatus { get; private set; } = "手机静音时也可能大声响铃";

    [ObservableProperty]
    public partial bool CanStartRing { get; private set; } = true;

    // 重新连接或上次结果未知时，用户仍可直接停止，无需先让手机再次响铃。
    [ObservableProperty]
    public partial bool CanStopRing { get; private set; } = true;

    internal void SetRing(bool start)
    {
        if (_disposed || !(start ? CanStartRing : CanStopRing)) return;
        DiagnosticLog.Info("Ring", start ? "开始查找手机。" : "停止查找手机。");
        CanStartRing = false;
        CanStopRing = start;
        RingStatus = start ? "正在连接手机…" : "正在停止响铃…";
        var current = SetRingAsync(start, ++_ringRevision);
        _ringWork = _ringWork.IsCompleted ? current : Task.WhenAll(_ringWork, current);
    }

    private async Task SetRingAsync(bool start, int revision)
    {
        bool IsCurrent() => !_disposed && revision == _ringRevision;
        var progress = new Progress<DeviceRingProgress>(phase =>
        {
            if (!IsCurrent()) return;
            RingStatus = phase switch
            {
                DeviceRingProgress.WaitingForPhone => "正在等待手机确认…",
                DeviceRingProgress.Accepted => "手机已接收请求，等待响铃…",
                DeviceRingProgress.Ringing => "手机正在响铃",
                _ => RingStatus
            };
        });

        string message;
        try
        {
            var result = await session.SetRingAsync(start, progress);
            DiagnosticLog.Info("Ring", $"查找手机结果：{result}。");
            message = result switch
            {
                DeviceRingResult.Cancelled => "已取消响铃请求",
                DeviceRingResult.StopAccepted => "手机已接收停止请求，尚未确认是否已停止",
                DeviceRingResult.Stopped => "手机已停止响铃",
                DeviceRingResult.Interrupted => "手机响铃已中断",
                DeviceRingResult.AudioFocusLost => "手机失去音频焦点，响铃已停止",
                DeviceRingResult.Expired => "手机响铃时间已到，已自动停止",
                DeviceRingResult.StoppedOnPhone => "已在手机上停止响铃",
                DeviceRingResult.ServiceClosed => "手机已关闭查找服务，响铃状态未知",
                DeviceRingResult.Unsupported => "当前设备未提供响铃服务",
                DeviceRingResult.Failed => start ? "手机未能响铃，请重试" : "手机未能停止响铃，请重试",
                DeviceRingResult.Unconfirmed => "等待手机确认超时，仍可尝试停止响铃",
                _ => "无法确认手机响铃状态"
            };
        }
        catch (TransferDeviceUnavailableException error)
        {
            DiagnosticLog.Warning("Ring", "查找手机设备不可用。");
            message = error.Message;
        }
        catch (TimeoutException)
        {
            DiagnosticLog.Warning("Ring", "查找手机超时。");
            message = "连接手机超时，请重试";
        }
        catch (OperationCanceledException)
        {
            DiagnosticLog.Warning("Ring", "查找手机连接断开。");
            message = "与手机的连接已断开，请刷新设备";
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Ring", "查找手机失败", error);
            message = "无法确认响铃状态，请检查手机的互联互通设置和网络连接";
        }

        // 手机可能先后上报开始和停止，已排入 UI 线程的旧进度也须失效。
        if (!IsCurrent()) return;
        _ringRevision++;
        RingStatus = message;
        CanStartRing = CanStopRing = true;
    }
}
