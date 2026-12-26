namespace OhMyHyperConnect.Core.Cloud;

/// <summary>列表的后续页可能补充私密父级或同一条目的撤权记录。只根据当前会话的内存索引复核。</summary>
public interface ICloudNoteVisibility
{
    bool IsNoteVisible(CloudServiceItem item);
}

public sealed partial class CloudLibrary
{
    public CloudServicePage ReviewNotes(CloudServicePage page)
    {
        if (Lifetime.IsCancellationRequested) return new CloudServicePage([]);
        if (_services is not ICloudNoteVisibility provider) return page;
        var visible = page.Items.Where(item =>
            ServiceOf(item) == CloudService.Notes && provider.IsNoteVisible(item)).ToArray();
        if (visible.Length == page.Items.Count) return page;
        // 后页中的受限记录已经单独计数。撤下冲突的旧副本，保留仍可见条目的原始对象与顺序。
        return page with
        {
            Items = visible,
            InvalidCount = checked(page.InvalidCount + page.Items.Count - visible.Length)
        };
    }
}
