using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IDeviceCameraResolutionTransport
{
    public Task PreviewCameraAsync(TransferDevice device, ChannelReader<CameraLens> switches,
        IProgress<CameraProgress> progress, Action<CameraLens, CameraFrame> display,
        CancellationToken cancellationToken) =>
        UseDeviceAsync(device, (client, token) =>
            client.PreviewCameraAsync(device, switches, progress, display, token), cancellationToken);

    public Task PreviewCameraWithResolutionAsync(TransferDevice device, ChannelReader<CameraSelection> switches,
        IProgress<CameraProgress> progress, Action<CameraSelection, CameraFrame> display,
        CancellationToken cancellationToken) =>
        PreviewCameraWithResolutionAsync(device, switches, progress, display, cancellationToken, null);

    public Task PreviewCameraWithResolutionAsync(TransferDevice device, ChannelReader<CameraSelection> switches,
        IProgress<CameraProgress> progress, Action<CameraSelection, CameraFrame> display,
        CancellationToken cancellationToken, Func<CameraSelection, bool>? needsKeyFrame) =>
        UseDeviceAsync(device, (client, token) => client.PreviewCameraAsync(
            device, switches.ReadAsync, progress, display, token, needsKeyFrame), cancellationToken);
}
