using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace OhMyHyperConnect.Core.Cloud;

public enum CloudService { Gallery, Albums, Recordings, Notes, Todos }

public sealed record CloudServiceItem(string Id, string Name, DateTimeOffset? Modified = null,
    long? Size = null, string? Sha1 = null, string? Description = null, bool IsVideo = false)
{
    // 受保护的列表项在读取详情时须再次确认，避免误用普通下载地址。
    public bool IsProtected { get; init; }
    // 相册可能使用修改时间排序。另存原件时单独取用媒体时间。
    public DateTimeOffset? TakenAt { get; init; }
    public CloudRecordingInfo? Recording { get; init; }
    public CloudNoteMetadata? Note { get; init; }
    public CloudTodo? Todo { get; init; }
}

public enum CloudRecordingExclusion { Invalid, Removed, Restricted }

public sealed record CloudServicePage(IReadOnlyList<CloudServiceItem> Items, string? NextPage = null,
    int ProtectedCount = 0)
{
    // 私密条目只计数。仅在设备验证可以解锁本页内容时提供操作。
    public bool RequiresVerification { get; init; }
    // 仅原件因缺少授权被排除时需要重新查找，预览被锁和私密项目不触发重查。
    public bool HasLockedGalleryItems { get; init; }
    public bool HasIntegrityFailure { get; init; }
    public int InvalidCount { get; init; }
    // 已包含在 ProtectedCount 中。仅统计缺少可核对的相册加密信息的项目。
    public int UnsupportedGalleryCount { get; init; }

    // 仅携带本页排除的录音 ID，计数已包含其中的受限项和无效项。跨页查找自行合并。
    [JsonIgnore]
    public ImmutableDictionary<string, CloudRecordingExclusion> RecordingExclusions { get; init; } =
        ImmutableDictionary<string, CloudRecordingExclusion>.Empty;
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
    event Action? VerificationChanged;
    bool SupportsVerification(CloudService service);
    // 同一次设备验证可用于同一授权范围的多个视图。0 表示没有有效授权。
    long GetVerificationVersion(CloudService service) => 0;
    bool RequiresGalleryPreviewVerification(CloudServiceItem item) => false;
    Task RequestVerificationCodeAsync(CloudService service, CancellationToken cancellationToken);
    Task VerifyDeviceAsync(CloudService service, ReadOnlyMemory<char> code, CancellationToken cancellationToken);
}

public enum CloudRecordingDataError
{
    InvalidMetadata,
    MetadataChanged,
    DownloadAddress,
    Redirect,
    ContentRange,
    ContentEncoding,
    ContentLength,
    Truncated,
    ExcessLength,
    Checksum
}

/// <summary>仅传递录音服务的本地提示，不附带服务器响应或临时地址。</summary>
public sealed class CloudRecordingException(string message) : Exception(message)
{
    public CloudRecordingDataError? DataError { get; }

    public CloudRecordingException(CloudRecordingDataError error) : this(error switch
    {
        CloudRecordingDataError.InvalidMetadata => "录音信息格式无效，请刷新录音列表后重试。",
        CloudRecordingDataError.MetadataChanged => "录音存储信息与列表不一致，请刷新录音列表后重试。",
        CloudRecordingDataError.DownloadAddress => "录音下载地址无效，请刷新录音列表后重试。",
        CloudRecordingDataError.Redirect => "录音下载地址跳转异常，请稍后重试。",
        CloudRecordingDataError.ContentRange => "录音下载响应的文件范围无效，请重新下载。",
        CloudRecordingDataError.ContentEncoding => "录音下载响应使用了不支持的内容编码，请稍后重试。",
        CloudRecordingDataError.ContentLength => "录音下载响应声明的文件长度与列表不一致，请刷新录音列表后重试。",
        CloudRecordingDataError.Truncated => "录音下载提前结束，文件未收全，请重新下载。",
        CloudRecordingDataError.ExcessLength => "收到的录音超过列表中的文件大小，请刷新录音列表后重试。",
        CloudRecordingDataError.Checksum => "录音文件的 SHA-1 校验失败，请刷新录音列表后重新下载。",
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    }) => DataError = error;
}

public interface ICloudNoteExport
{
    Task<string> ReadNoteMarkdownAsync(CloudServiceItem item, CancellationToken cancellationToken);
}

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
