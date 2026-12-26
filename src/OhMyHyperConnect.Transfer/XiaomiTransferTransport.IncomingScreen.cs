using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IIncomingScreenTransport
{
    public Task ListenForScreenAsync(TransferDevice device,
        Func<ScreenInvitation, CancellationToken, Task<bool>> offer, CancellationToken cancellationToken) =>
        UseDeviceAsync(device, (client, token) => client.ListenForScreenAsync(offer, token), cancellationToken);

    public Task MirrorScreenAsync(TransferDevice device, ScreenInvitation invitation,
        Action<ReadOnlyMemory<byte>> display, CancellationToken cancellationToken,
        ChannelReader<ScreenInput> input, Func<bool>? needsKeyFrame) =>
        UseDeviceAsync(device, (client, token) =>
            client.MirrorScreenAsync(display, token, input, needsKeyFrame, invitation), cancellationToken);
}
