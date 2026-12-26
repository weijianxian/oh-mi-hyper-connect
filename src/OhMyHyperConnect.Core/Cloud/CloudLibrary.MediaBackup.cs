namespace OhMyHyperConnect.Core.Cloud;

public readonly record struct CloudMediaBackupOptions(bool Incremental, bool PreserveTime);

public sealed record CloudMediaSaveResult(string Path, bool Skipped = false, string? TimeWarning = null)
{
    public override string ToString() => nameof(CloudMediaSaveResult);
}

/// <summary>整批共用的目标目录不可用，停止继续处理其余原件。</summary>
public sealed class CloudMediaDestinationException()
    : IOException("保存位置不可用，请选择有读写权限且不含链接或云占位符的普通文件夹。");

/// <summary>已有原件通过本地校验后，仍须按正常下载的权限检查确认本次授权。</summary>
public interface ICloudMediaAccess
{
    Task VerifyMediaAccessAsync(CloudService service, CloudServiceItem item, CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    public bool SupportsMediaAccessCheck => !Lifetime.IsCancellationRequested && _services is ICloudMediaAccess;

    public Task VerifyMediaAccessAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            var service = ServiceOf(item);
            if (service is not (CloudService.Gallery or CloudService.Recordings) ||
                _services is not ICloudMediaAccess access)
                throw new CloudItemAccessException();
            await access.VerifyMediaAccessAsync(service, item, token).ConfigureAwait(false);
            return true;
        }, cancellationToken);
}
