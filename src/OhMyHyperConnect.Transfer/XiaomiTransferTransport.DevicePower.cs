using System.Net.Sockets;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IDevicePowerTransport
{
    public async Task<DevicePower?> GetDevicePowerAsync(TransferDevice device, CancellationToken cancellationToken)
    {
        // 总时限包括等待共享 PC 主连接、服务认证及本次设备信息应答。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        DevicePower? power = null;
        try
        {
            await UseDeviceAsync(device, async (client, token) =>
            {
                power = await client.GetDevicePowerAsync(device, token);
                token.ThrowIfCancellationRequested();
            }, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return power;
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException
                                      or InvalidDataException or SocketException or TransferDeviceUnavailableException)
        {
            // 手机可能只支持共享通道中的其他业务，拒绝、断开或超时都没有可展示的读数。
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}
