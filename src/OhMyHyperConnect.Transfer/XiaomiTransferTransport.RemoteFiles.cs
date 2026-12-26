using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IRemoteFileTransport
{
    public async Task RunRemoteFilesAsync(TransferDevice device, IProgress<RemoteFileAccess> progress,
        Func<IRemoteFileSource, CancellationToken, Task> browse, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await UseDeviceAsync(device, (client, token) => client.RunRemoteFilesAsync(device, progress,
                (source, authorized) =>
                {
                    deadline.CancelAfter(Timeout.Infinite);
                    authorized.ThrowIfCancellationRequested();
                    return browse(source, authorized);
                }, token), deadline.Token);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("等待手机授权文件访问超时。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemoteFileException("手机文件连接已断开，请重新连接。");
        }
    }
}
