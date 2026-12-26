namespace OhMyHyperConnect.Core.Cloud;

/// <summary>同一次选择保存位置后，按原有顺序逐篇导出。设备验证后用同一批次重试当前篇。</summary>
public interface ICloudNoteFolderExport : IDisposable
{
    Task<CloudNoteSaveResult> SaveAsync(CloudServiceItem item, CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    /// <summary>复核原始笔记及其直属文件夹在本次登录中仍可见。</summary>
    public void CheckNoteExportAccess(CloudServiceItem item)
    {
        Lifetime.ThrowIfCancellationRequested();
        if (ServiceOf(item) != CloudService.Notes ||
            _services is ICloudNoteVisibility visibility && !visibility.IsNoteVisible(item))
            throw new CloudItemAccessException();
    }
}
