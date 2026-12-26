using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public enum DeviceRingProgress { WaitingForPhone, Accepted, Ringing }

public enum DeviceRingResult
{
    Cancelled,
    StopAccepted,
    Stopped,
    Interrupted,
    AudioFocusLost,
    Expired,
    StoppedOnPhone,
    ServiceClosed,
    Unsupported,
    Failed,
    Unconfirmed
}

/// <summary>StopRequested 只表示用户点击停止。会话取消只释放通道，不能触发手机操作。</summary>
public sealed record DeviceRingCommand(bool Start, IProgress<DeviceRingProgress> Progress,
    CancellationToken StopRequested);

public interface IDeviceRingTransport
{
    Task<DeviceRingResult> SetRingAsync(TransferDevice device, DeviceRingCommand command,
        CancellationToken cancellationToken);
}
