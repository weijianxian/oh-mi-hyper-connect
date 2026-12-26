namespace OhMyHyperConnect.Core.Cloud;

/// <summary>正文中一处可查看的图片。仅原对象有效，位置按纯文本的 UTF-16 下标计算。</summary>
public sealed class CloudNoteImage(int offset)
{
    public const string Marker = "[图片]";
    public int Offset { get; } = offset;
}

public sealed class CloudNoteDocument(string text, IReadOnlyList<CloudNoteImage> images)
{
    public string Text { get; } = text;
    public IReadOnlyList<CloudNoteImage> Images { get; } = images;
}

/// <summary>仅附件读取失败时使用。笔记本身的权限变化沿用正文读取的异常。</summary>
public sealed class CloudNoteImageException(string message) : Exception(message);

public interface ICloudNoteImages
{
    Task<CloudNoteDocument> ReadNoteWithImagesAsync(CloudServiceItem item, CancellationToken cancellationToken);
    Task<byte[]> ReadNoteImageAsync(CloudServiceItem item, CloudNoteImage image, CancellationToken cancellationToken);
}
