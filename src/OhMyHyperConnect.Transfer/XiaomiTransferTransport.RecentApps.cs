using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IRecentAppsTransport
{
    public async Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(
        TransferDevice device, CancellationToken cancellationToken)
    {
        // 总时限包括等待共享 PC 主连接和打开本次查询的独立逻辑通道。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        IReadOnlyList<RecentPhoneApp> apps = [];
        try
        {
            await UseDeviceAsync(device, async (client, token) =>
            {
                apps = await client.GetRecentAppsAsync(device, token);
                token.ThrowIfCancellationRequested();
            }, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return apps;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested)
                throw new TimeoutException("读取手机最近应用超时。", error);
            throw new IOException("读取最近应用时设备连接已断开。", error);
        }
    }
}
