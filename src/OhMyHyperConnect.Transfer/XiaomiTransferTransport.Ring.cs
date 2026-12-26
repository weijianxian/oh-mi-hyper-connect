using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IDeviceRingTransport
{
    public async Task<DeviceRingResult> SetRingAsync(TransferDevice device, DeviceRingCommand command,
        CancellationToken cancellationToken)
    {
        // 建连阶段点击停止只取消未发出的请求。通道就绪后由该通道接收用户的停止指令。
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        opening.CancelAfter(TimeSpan.FromSeconds(12));
        using var cancelOpening = command.StopRequested.Register(opening.Cancel);
        var result = DeviceRingResult.Unconfirmed;
        try
        {
            await UseDeviceAsync(device, async (client, token) =>
            {
                result = await client.SetRingAsync(device, command, ChannelReady, token);
            }, opening.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            if (!opening.IsCancellationRequested) throw new IOException("查找手机时连接已断开。", error);
            if (command.StopRequested.IsCancellationRequested) return DeviceRingResult.Cancelled;
            throw new TimeoutException("连接手机响铃服务超时。", error);
        }

        void ChannelReady()
        {
            cancelOpening.Dispose();
            opening.CancelAfter(Timeout.InfiniteTimeSpan);
            opening.Token.ThrowIfCancellationRequested();
        }
    }
}
