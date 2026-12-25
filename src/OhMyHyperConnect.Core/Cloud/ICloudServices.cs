namespace OhMyHyperConnect.Core.Cloud;

public enum CloudService { Gallery, Albums, Recordings, Notes }

public sealed record CloudServiceItem(string Id, string Name, DateTimeOffset? Modified = null,
    long? Size = null, string? Sha1 = null, string? Description = null, bool IsVideo = false);

public sealed record CloudServicePage(IReadOnlyList<CloudServiceItem> Items, string? NextPage = null,
    int ProtectedCount = 0);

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
