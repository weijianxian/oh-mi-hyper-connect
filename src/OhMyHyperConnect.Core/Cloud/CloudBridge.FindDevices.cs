namespace OhMyHyperConnect.Core.Cloud;

public sealed partial class CloudBridge
{
    public bool SupportsFindDevices => drive is ICloudFindDevices;

    public Task<CloudFindDeviceList> ListFindDevicesAsync(CancellationToken cancellationToken) =>
        ReadFindDevicesAsync(static (service, token) => service.ListFindDevicesAsync(token), cancellationToken);

    public Task<CloudFindDevice> GetFindDeviceStatusAsync(CloudFindDevice device, CancellationToken cancellationToken) =>
        ReadFindDevicesAsync((service, token) => service.GetFindDeviceStatusAsync(device, token), cancellationToken);

    private async Task<T> ReadFindDevicesAsync<T>(Func<ICloudFindDevices, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken) where T : class
    {
        if (drive is not ICloudFindDevices service) throw new NotSupportedException();
        LoginSession session;
        lock (_gate) session = _session ?? throw new CloudLoginRequiredException();
        T? result = null;
        try
        {
            await RunAsync(async token =>
            {
                // 排队期间切换授权时，连同账号重新登录也须重新发起。
                if (!ReferenceEquals(session, _session)) throw new OperationCanceledException();
                if (Status.IsRootProtected) throw new CloudEncryptionException(isRoot: true);
                using var request = session.Link(token);
                result = await read(service, request.Token).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (CloudLoginRequiredException)
        {
            // RunAsync 已完成签退，通知云服务页面收起旧内容并恢复扫码入口。
            if (!Status.IsSignedIn) AuthorizationExpired?.Invoke();
            throw;
        }
        return result ?? throw new InvalidDataException();
    }
}
