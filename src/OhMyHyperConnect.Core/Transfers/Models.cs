namespace OhMyHyperConnect.Core.Transfers;

public sealed record TransferDevice(string Id, string Name)
{
    // 连接标识 Id 可以随网络变化。认证适配器单独提供跨端点的设备身份。
    public string StableId { get; init; } = Id;
}
public sealed record TransferFile(string Name, long Size);

public enum TransferDirection { Send, Receive }

public enum TransferPhase
{
    Preparing,
    WaitingForConfirmation,
    Transferring,
    Verifying,
    Completed,
    Declined,
    Cancelled,
    Failed
}

public sealed record TransferProgress(
    TransferPhase Phase,
    long BytesTransferred,
    long TotalBytes,
    string CurrentFile = "");

public sealed record TransferSnapshot(
    Guid Id,
    TransferDirection Direction,
    TransferDevice Device,
    IReadOnlyList<TransferFile> Files,
    TransferProgress Progress,
    string? Destination = null,
    string? Error = null)
{
    public bool IsFinished => Progress.Phase is TransferPhase.Completed or TransferPhase.Declined
        or TransferPhase.Cancelled or TransferPhase.Failed;
}

public sealed class TransferDeclinedException() : Exception("接收方已拒绝本次传输。");
public sealed class RemoteCancelledException() : Exception("对方已取消传输。");
public sealed class TransferDeviceUnavailableException() : Exception("设备身份已变化，请刷新后重新选择。");
