namespace OhMyHyperConnect.Core.Transfers;

/// <summary>上次认证时的局域网端点与本机网络信息。重连时仍须核对网络并重新认证设备。</summary>
public sealed record DeviceReconnectHint(string Address, int Port, string AdapterId, string LocalAddress,
    int PrefixLength, string Gateway, DateTimeOffset VerifiedAt);

public sealed record TransferDevice(string Id, string Name)
{
    // 连接标识 Id 可以随网络变化。认证适配器单独提供跨端点的设备身份。
    public string StableId { get; init; } = Id;
    public DeviceReconnectHint? ReconnectHint { get; init; }

    // 代次只属于会话发布的在线快照。设备名称可在同一次连接中变化。
    internal Guid ConnectionGeneration { get; init; }

    public bool IsSameConnection(TransferDevice? other) =>
        other != null && Id == other.Id && StableId == other.StableId &&
        ConnectionGeneration == other.ConnectionGeneration;

    // 保留设备描述原有的值相等语义，绑定在线操作时显式比较连接。
    public bool Equals(TransferDevice? other) =>
        other != null && Id == other.Id && StableId == other.StableId && Name == other.Name;

    public override int GetHashCode() => HashCode.Combine(Id, StableId, Name);
}
public sealed record TransferFile(string Name, long Size);

// 与发送源复核共用。创建和最后写入时间均为原始 Windows FILETIME。
public readonly record struct FileSourceStamp(uint Volume, ulong Index, long Length, long Created, long LastWrite);

// Original 是已确认清单中的原条目，Path 是处理重名后实际提交的完整路径。
public sealed record ReceivedFile(string Path, TransferFile Original, FileSourceStamp Stamp);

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
    string CurrentFile = "")
{
    // 发送清单准备完毕、接收单个文件提交成功时，适配器可随进度附带本次更新。
    public IReadOnlyList<TransferFile>? PreparedFiles { get; init; }
    public string? SavedPath { get; init; }
    // 只有能将已校验的文件句柄绑定到最终路径时才随 SavedPath 上报。
    public ReceivedFile? SavedFile { get; init; }
}

public sealed record TransferSnapshot(
    Guid Id,
    TransferDirection Direction,
    TransferDevice Device,
    IReadOnlyList<TransferFile> Files,
    TransferProgress Progress,
    string? Destination = null,
    string? Error = null)
{
    public DateTimeOffset? StartedAt { get; init; }
    public TimeSpan? Duration { get; init; }
    // 按实际落盘顺序记录，不能与清单按下标配对。
    public IReadOnlyList<string> ReceivedPaths { get; init; } = [];
    // 仅包含身份已经核实的条目。旧适配器或部分文件系统可能只提供路径。
    public IReadOnlyList<ReceivedFile> ReceivedFiles { get; init; } = [];

    public bool IsFinished => Progress.Phase is TransferPhase.Completed or TransferPhase.Declined
        or TransferPhase.Cancelled or TransferPhase.Failed;
}

public sealed class TransferDeclinedException() : Exception("接收方已拒绝本次传输。");
public sealed class RemoteCancelledException() : Exception("对方已取消传输。");
public sealed class TransferDeviceUnavailableException() : Exception("设备身份已变化，请刷新后重新选择。");
