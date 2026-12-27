using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    internal sealed record GalleryPosition(int Number, int Count, Action? Previous, Action? Next);

    internal delegate Task<string?> OpenMediaItem(CloudLibrary library, CloudService service,
        CloudServiceItem item, GalleryPosition? gallery, CancellationToken token);

    private readonly OpenMediaItem? _openMediaItem;

    internal CloudLibraryViewModel(OpenMediaItem openMediaItem,
        Func<CloudLibrary, CloudService, CancellationToken, Task<bool>> verifyDevice,
        Func<CancellationToken, Task<string?>> chooseMediaFolder, SaveMediaFile saveMediaFile)
        : this((library, service, item, token) => openMediaItem(library, service, item, null, token),
            verifyDevice, chooseMediaFolder, saveMediaFile)
    {
        _openMediaItem = openMediaItem;
    }

    internal void Open(CloudServiceItem item, IReadOnlyList<CloudServiceItem> visibleItems)
    {
        if (Service != CloudService.Gallery || _openMediaItem == null)
        {
            Open(item);
            return;
        }
        if (IsBusy || Library is not { } library || Page is not { } page ||
            visibleItems.Count == 0 || visibleItems.Count > page.Items.Count) return;

        // 固定网格的显示顺序，只接受本页或本次查找结果的原对象。
        var available = new HashSet<CloudServiceItem>(page.Items, ReferenceEqualityComparer.Instance);
        var items = visibleItems.ToList();
        var index = items.FindIndex(entry => ReferenceEquals(entry, item));
        if (index < 0 || !items.All(available.Remove)) return;

        StartMediaOperation(async token =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var current = items[index];
                if (!ReferenceEquals(Page, page) || !page.Items.Any(entry => ReferenceEquals(entry, current))) return;

                // 按钮只记录方向。等待本项的播放、解码和临时流全部释放后再打开相邻项。
                var step = 0;
                var position = new GalleryPosition(index + 1, items.Count,
                    index > 0 ? () => step = -1 : null,
                    index + 1 < items.Count ? () => step = 1 : null);
                string? path;
                try { path = await _openMediaItem(library, CloudService.Gallery, current, position, token); }
                catch (Exception error) when (IsRestricted(error))
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(Page, page)) return;
                    MediaResult = null;
                    RemoveRestrictedItem(page, current, error);
                    if (step == 0) throw;
                    page = Page!;
                    items.RemoveAt(index);
                    if (step < 0) index--;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (step == 0)
                {
                    if (!ReferenceEquals(Page, page)) return;
                    if (path != null) MediaResult = null;
                    Message = path == null ? PageMessage(page) : $"已保存到 {path}";
                    return;
                }
                index += step;
            }
        });
    }
}
