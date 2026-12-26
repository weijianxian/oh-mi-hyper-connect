namespace OhMyHyperConnect.Core.Cloud;

/// <summary>文件按实际写出的图片计数，跳过和失败按正文中保留的图片标记计数。</summary>
public readonly record struct CloudNoteArchiveStats(int Files, int Skipped, int Failed);

public sealed record CloudNoteArchive(string Markdown, CloudNoteArchiveStats Images)
{
    public override string ToString() => nameof(CloudNoteArchive);
}

public sealed record CloudNoteSaveResult(string Path, CloudNoteArchiveStats Images = default)
{
    public override string ToString() => nameof(CloudNoteSaveResult);
}

/// <summary>仅在回调期间借用已核验的单张图片，所有文件暂存到同一篇笔记的独立目录。</summary>
public delegate Task WriteNoteImage(string name, ReadOnlyMemory<byte> bytes, CancellationToken token);

public interface ICloudNoteArchive
{
    Task<CloudNoteArchive> ReadNoteArchiveAsync(CloudServiceItem item, WriteNoteImage writeImage,
        CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    public bool SupportsNoteArchives => !Lifetime.IsCancellationRequested && _services is ICloudNoteArchive;

    public Task<CloudNoteArchive> ReadNoteArchiveAsync(CloudServiceItem item, WriteNoteImage writeImage,
        CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            if (_services is not ICloudNoteArchive archive) throw new CloudItemAccessException();
            CheckNoteExportAccess(item);
            var result = await archive.ReadNoteArchiveAsync(item, writeImage, token).ConfigureAwait(false);
            // 下载多张图片期间列表可能已变更。提交整篇前复核文件夹名称、父链和撤权记录。
            token.ThrowIfCancellationRequested();
            CheckNoteExportAccess(item);
            return result;
        }, cancellationToken);
}
