using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IClipboardContentTransport
{
    public Task SyncClipboardAsync(TransferDevice device, ClipboardOptions options,
        IAsyncEnumerable<ClipboardContent> outgoing, Func<ClipboardWrite> prepareWrite,
        Action ready, CancellationToken cancellationToken) =>
        UseDeviceAsync(device, (client, token) =>
        {
            if (device.StableId != device.Id && device.StableId != client.PeerFullId)
                throw new TransferDeviceUnavailableException();
            return client.SyncClipboardAsync(options, outgoing, prepareWrite, ready, token);
        }, cancellationToken);
}
