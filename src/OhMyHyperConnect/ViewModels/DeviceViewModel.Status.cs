using OhMyHyperConnect.Core.Devices;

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
                show(status, status == null ? "正在等待设备连接…" : "");
            }
            message = "设备连接已结束。";
        }
        catch (Exception) when (!Active()) { return; }
        catch (NotSupportedException) { message = "当前连接不支持查看设备信息。"; }
        catch (OperationCanceledException) { message = "设备连接已结束。"; }
        catch (Exception) { message = "无法读取设备信息，请重新打开。"; }
        if (Active()) show(null, message);
    }
}
