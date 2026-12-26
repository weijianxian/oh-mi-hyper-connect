using System.Globalization;

namespace OhMyHyperConnect.Core.Cloud;

public enum CloudMediaLayout { Flat, YearMonth, Category }

public readonly record struct CloudMediaBackupSettings(CloudMediaBackupOptions Options, CloudMediaLayout Layout,
    CloudServiceItem? Album = null)
{
    public override string ToString() => nameof(CloudMediaBackupSettings);
}

public enum CloudMediaPreviewAction { Add, Skip, Rename, Unavailable }

public sealed record CloudMediaPreviewItem(CloudMediaPreviewAction Action, string RelativePath, long? Size,
    string? Error = null)
{
    public override string ToString() => nameof(CloudMediaPreviewItem);
}

/// <summary>预览仅反映核对时的本机状态。确认后仍按原条目重新核对本机文件和云端权限。</summary>
public interface ICloudMediaBackup
{
    string Folder { get; }
    IReadOnlyList<CloudMediaPreviewItem> Entries { get; }
    Task<CloudMediaSaveResult> SaveAsync(CloudServiceItem item, Func<Stream, CancellationToken, Task> download,
        CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    // 仅返回分类名称。Windows 适配器把它处理为单个合法路径段。
    public string? MediaBackupGroup(CloudServiceItem item, CloudMediaBackupSettings settings)
    {
        Lifetime.ThrowIfCancellationRequested();
        var service = ServiceOf(item);
        if (service is not (CloudService.Gallery or CloudService.Recordings) ||
            settings.Album is { } album && (service != CloudService.Gallery || ServiceOf(album) != CloudService.Albums))
            throw new CloudItemAccessException();

        var recording = service == CloudService.Recordings;
        return settings.Layout switch
        {
            CloudMediaLayout.Flat => null,
            CloudMediaLayout.YearMonth => CloudGalleryDateRange.DayOf(recording ? item.Recording?.RecordedAt : item.TakenAt)
                ?.ToString("yyyy-MM", CultureInfo.InvariantCulture) ?? "日期未知",
            CloudMediaLayout.Category when recording => item.Recording?.KindName ?? "其他录音",
            CloudMediaLayout.Category => settings.Album?.Name ?? (item.IsVideo ? "视频" : "照片"),
            _ => throw new ArgumentOutOfRangeException(nameof(settings))
        };
    }
}
