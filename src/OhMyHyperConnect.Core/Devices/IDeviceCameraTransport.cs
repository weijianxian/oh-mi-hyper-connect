using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public enum CameraLens { Rear, Front }
public enum CameraResolution { P720, P1080 }
public enum CameraCodec { H264, Hevc }
public enum CameraStage { Authorizing, Starting }

public readonly record struct CameraSelection(CameraLens Lens, CameraResolution Resolution = CameraResolution.P720)
{
    public (int Width, int Height) Size => Resolution switch
    {
        CameraResolution.P720 => (1280, 720),
        CameraResolution.P1080 => (1920, 1080),
        _ => throw new ArgumentOutOfRangeException(nameof(Resolution))
    };
}

public readonly record struct CameraProgress(CameraLens Lens, CameraStage Stage)
{
    public CameraResolution Resolution { get; init; }
}

public sealed record CameraFrame(CameraCodec Codec, int Width, int Height, byte[] Data,
    TimeSpan Timestamp, TimeSpan Duration, bool IsKeyFrame, bool Discontinuous);

/// <summary>仅在预览窗口可见期间使用。切换请求由用户发起，旧镜头关闭后再申请新镜头。</summary>
public interface IDeviceCameraTransport
{
    Task PreviewCameraAsync(TransferDevice device, ChannelReader<CameraLens> switches,
        IProgress<CameraProgress> progress, Action<CameraLens, CameraFrame> display,
        CancellationToken cancellationToken);
}

/// <summary>默认后置 720p。镜头和分辨率一起切换，帧按原请求分发，实际尺寸以帧为准。</summary>
public interface IDeviceCameraResolutionTransport : IDeviceCameraTransport
{
    Task PreviewCameraWithResolutionAsync(TransferDevice device, ChannelReader<CameraSelection> switches,
        IProgress<CameraProgress> progress, Action<CameraSelection, CameraFrame> display,
        CancellationToken cancellationToken);

    /// <summary>仅为当前镜头和分辨率查询播放队列的恢复需求。</summary>
    Task PreviewCameraWithResolutionAsync(TransferDevice device, ChannelReader<CameraSelection> switches,
        IProgress<CameraProgress> progress, Action<CameraSelection, CameraFrame> display,
        CancellationToken cancellationToken, Func<CameraSelection, bool>? needsKeyFrame) =>
        PreviewCameraWithResolutionAsync(device, switches, progress, display, cancellationToken);
}

/// <summary>只携带本机生成的提示，手机返回的正文、密钥和标识不进入界面。</summary>
public sealed class CameraUnavailableException(string message) : Exception(message);
