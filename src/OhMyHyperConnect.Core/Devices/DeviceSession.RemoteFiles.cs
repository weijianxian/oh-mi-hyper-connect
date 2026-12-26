namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private Task _remoteFilesFinished = Task.CompletedTask;

    public bool SupportsRemoteFiles => transport is IRemoteFileTransport;

    public Task RunRemoteFilesAsync(IProgress<RemoteFileAccess> progress, IProgress<RemoteFileBrowser> ready,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (transport is not IRemoteFileTransport files) throw new NotSupportedException();

            // 快速关闭再打开时，先等旧授权和正在写入的临时文件一起释放。
            return QueueQuery(async (target, token) =>
            {
                await files.RunRemoteFilesAsync(target, progress,
                    (source, lifetime) => RemoteFileBrowser.RunAsync(source, ready, lifetime), token);
                return true;
            }, ref _remoteFilesFinished, cancellationToken);
        }
    }
}
