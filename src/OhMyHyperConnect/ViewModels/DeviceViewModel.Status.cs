using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    internal event Action? DeviceStatusDismissed;

    internal void DismissDeviceStatus() => DeviceStatusDismissed?.Invoke();

    internal async Task WatchDeviceStatusAsync(MainViewModel owner, Action<DeviceStatus?, string> show,
        CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && IsCurrentDevice(owner);
        if (!Active()) return;
        string message;
        try
        {
            await foreach (var status in session.WatchDeviceStatusAsync(token))
            {
                if (!Active()) return;
                if (status is not null)
                    DiagnosticLog.Info("DeviceStatus", $"设备状态更新：亮屏={status.IsScreenOn}。");
                show(status, status == null ? "正在等待设备连接…" : "");
            }
            message = "设备连接已结束。";
        }
        catch (Exception) when (!Active()) { return; }
        catch (NotSupportedException)
        {
            DiagnosticLog.Warning("DeviceStatus", "当前连接不支持设备信息。");
            message = "当前连接不支持查看设备信息。";
        }
        catch (OperationCanceledException) { message = "设备连接已结束。"; }
        catch (Exception error)
        {
            DiagnosticLog.Exception("DeviceStatus", "读取设备信息失败", error);
            message = "无法读取设备信息，请重新打开。";
        }
        if (Active()) show(null, message);
    }
}
