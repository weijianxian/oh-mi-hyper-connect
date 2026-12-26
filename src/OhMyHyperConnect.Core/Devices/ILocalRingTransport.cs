using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public enum LocalRingCommand { Start, Stop, GetStatus, StopService }

public readonly record struct LocalRingRequest(LocalRingCommand Command, long Timestamp = 0);

public enum LocalRingState { Listening, Ringing, StoppedByPhone, StoppedByUser, TimedOut, Interrupted, AudioFailed }

/// <summary>成功时返回独占本次提示音的句柄，释放即停止。播放失败或已被其他设备占用时返回 null。</summary>
public interface ILocalRingAudio
{
    IDisposable? TryStart();
}

/// <summary>仅交付当前已认证通道的查找命令。空命令表示本机主动上报停止原因。</summary>
public interface ILocalRingChannel
{
    Task<LocalRingRequest> ReceiveAsync(CancellationToken cancellationToken);
    Task ReplyAsync(LocalRingCommand? command, LocalRingState state, CancellationToken cancellationToken);
}

public interface ILocalRingTransport
{
    /// <summary>一次只交付一条入站通道，撤权或断线时取消该通道并等待处理结束。</summary>
    Task ListenForLocalRingAsync(TransferDevice device, Action ready,
        Func<ILocalRingChannel, CancellationToken, Task> serve, CancellationToken cancellationToken);
}
