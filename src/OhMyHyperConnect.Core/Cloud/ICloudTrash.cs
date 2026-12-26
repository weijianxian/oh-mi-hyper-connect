namespace OhMyHyperConnect.Core.Cloud;

public enum CloudTrashSource { Drive, Recordings, Gallery }

/// <summary>只读展示信息。云盘提供修改时间，相册和录音提供删除时间。</summary>
public sealed record CloudTrashItem(string Name, long Size, DateTimeOffset? ModifiedAt = null,
    DateTimeOffset? DeletedAt = null, string? RecordingDescription = null)
{
    public bool? IsGalleryVideo { get; init; }
}

public sealed record CloudTrashPage(CloudTrashSource Source, int Number, IReadOnlyList<CloudTrashItem> Items,
    int RestrictedCount, int InvalidCount, bool HasMore, bool IsTruncated);

/// <summary>首次读取和刷新传 null。翻页只接受同一授权、同一服务返回的原始页对象。</summary>
public interface ICloudTrash
{
    // 相册仅支持首批。云端仍有内容时通过 IsTruncated 提示，不能用该页继续读取。
    const int GalleryBatchLimit = 50;

    Task<CloudTrashPage> ListTrashAsync(CloudTrashSource source, CloudTrashPage? previous,
        CancellationToken cancellationToken);
}
