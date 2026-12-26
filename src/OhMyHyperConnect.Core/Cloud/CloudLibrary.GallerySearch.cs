using System.Runtime.CompilerServices;

namespace OhMyHyperConnect.Core.Cloud;

/// <summary>只包含候选的展示信息。查询参数由相册适配器按原对象保管。</summary>
public sealed class CloudGallerySuggestion(string category, string title, long? count)
{
    public string Category { get; } = category;
    public string Title { get; } = title;
    public long? Count { get; } = count;
}

public sealed record CloudGallerySuggestions(IReadOnlyList<CloudGallerySuggestion> Items,
    int RestrictedCount = 0, int InvalidCount = 0);

public sealed class CloudGallerySearchException(string message) : Exception(message);

public interface ICloudGallerySearch
{
    Task<CloudGallerySuggestions> GetGallerySuggestionsAsync(string query, CancellationToken cancellationToken);

    // 首次选择传 null，翻页只接受同一候选上次返回的原页。
    Task<CloudServicePage> ListGallerySearchAsync(CloudGallerySuggestion suggestion, CloudServicePage? previous,
        CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    public const int GalleryQueryLimit = 256;
    private readonly ConditionalWeakTable<CloudGallerySuggestion, Origin> _gallerySuggestions = new();
    private readonly ConditionalWeakTable<CloudServicePage, CloudGallerySuggestion> _gallerySearchPages = new();

    public bool SupportsGallerySearch => !Lifetime.IsCancellationRequested && _services is ICloudGallerySearch;

    public Task<CloudGallerySuggestions> GetGallerySuggestionsAsync(string query, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            if (_services is not ICloudGallerySearch search) throw new CloudItemAccessException();
            var result = await search.GetGallerySuggestionsAsync(query, token).ConfigureAwait(false);
            var origin = new Origin(CloudService.Gallery);
            foreach (var suggestion in result.Items)
            {
                token.ThrowIfCancellationRequested();
                _gallerySuggestions.Add(suggestion, origin);
            }
            return result;
        }, cancellationToken);

    public Task<CloudServicePage> ListGallerySearchAsync(CloudGallerySuggestion suggestion, CloudServicePage? previous,
        CancellationToken cancellationToken) => RunAsync(async token =>
    {
        if (_services is not ICloudGallerySearch search || !_gallerySuggestions.TryGetValue(suggestion, out var origin) ||
            previous != null && (!_gallerySearchPages.TryGetValue(previous, out var owner) ||
                !ReferenceEquals(owner, suggestion)))
            throw new CloudItemAccessException();

        var page = await search.ListGallerySearchAsync(suggestion, previous, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page.NextPage != null)
        {
            if (string.IsNullOrWhiteSpace(page.NextPage) || page.NextPage == previous?.NextPage)
                throw new InvalidDataException("相册搜索分页未继续，请重新搜索。");
            _gallerySearchPages.Add(page, suggestion);
        }
        foreach (var item in page.Items)
        {
            if (_items.GetValue(item, _ => origin).Service != CloudService.Gallery) throw new InvalidDataException();
        }
        return page;
    }, cancellationToken);
}
