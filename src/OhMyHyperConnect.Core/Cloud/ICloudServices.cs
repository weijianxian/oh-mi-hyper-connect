namespace OhMyHyperConnect.Core.Cloud;

public enum CloudService { Gallery, Albums, Recordings, Notes }

public sealed record CloudServiceItem(string Id, string Name, DateTimeOffset? Modified = null,
    long? Size = null, string? Sha1 = null, string? Description = null, bool IsVideo = false)
{
    // 受保护的列表项在读取详情时须再次确认，避免误用普通下载地址。
    public bool IsProtected { get; init; }
}

public sealed record CloudServicePage(IReadOnlyList<CloudServiceItem> Items, string? NextPage = null,
    int ProtectedCount = 0)
{
    // 私密条目只计数。仅在设备验证可以解锁本页内容时提供操作。
    public bool RequiresVerification { get; init; }
    public bool HasIntegrityFailure { get; init; }
}

public sealed class CloudContentIntegrityException()
    : Exception("受保护的内容未通过解密校验，请刷新或在小米云服务网页版查看。");

public sealed class CloudVerificationRequiredException()
    : Exception("请在信任设备上获取验证码，验证后继续访问。");

public sealed class CloudVerificationException(string message, bool requiresNewCode = false) : Exception(message)
{
    public bool RequiresNewCode { get; } = requiresNewCode;
}

/// <summary>已登录云服务中的设备验证。只在用户主动操作时发送或提交验证码。</summary>
public interface ICloudDeviceVerification
{
    bool SupportsVerification(CloudService service);
    Task RequestVerificationCodeAsync(CloudService service, CancellationToken cancellationToken);
    Task VerifyDeviceAsync(CloudService service, ReadOnlyMemory<char> code, CancellationToken cancellationToken);
}

/// <summary>仅传递录音服务的本地提示，不附带服务器响应或临时地址。</summary>
public sealed class CloudRecordingException(string message) : Exception(message);

/// <summary>复用云盘授权。列表逐页读取，缩略图和预览只保留在当前会话。</summary>
public interface ICloudServices
{
    Task<CloudServicePage> ListGalleryAsync(bool albums, string? albumId, string? page, CancellationToken cancellationToken);
    Task<byte[]?> GetThumbnailAsync(CloudServiceItem item, bool large, CancellationToken cancellationToken);
    Task DownloadGalleryAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken);
    Task<CloudServicePage> ListRecordingsAsync(string? page, CancellationToken cancellationToken);
    Task DownloadRecordingAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken);
    Task<CloudServicePage> ListNotesAsync(string? page, CancellationToken cancellationToken);
    Task<string> ReadNoteAsync(CloudServiceItem item, CancellationToken cancellationToken);
}
