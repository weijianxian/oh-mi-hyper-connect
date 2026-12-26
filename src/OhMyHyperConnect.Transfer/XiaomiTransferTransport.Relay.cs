using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IAppRelayTransport
{
    public async Task<AppRelayPreview?> GetAppRelayAsync(TransferDevice device, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        AppRelayPreview? preview = null;
        try
        {
            await UseDeviceAsync(device, async (client, token) =>
            {
                preview = await client.GetAppRelayAsync(device, token);
                token.ThrowIfCancellationRequested();
            }, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return preview;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException("获取应用接力超时。", error);
            throw new IOException("获取应用接力时连接已断开。", error);
        }
    }
}
