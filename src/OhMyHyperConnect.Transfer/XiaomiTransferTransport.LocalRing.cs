using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : ILocalRingTransport
{
    public Task ListenForLocalRingAsync(TransferDevice device, Action ready,
        Func<ILocalRingChannel, CancellationToken, Task> serve, CancellationToken cancellationToken) =>
        UseDeviceAsync(device, (client, token) => client.ListenForLocalRingAsync(device, ready, serve, token),
            cancellationToken);
}
