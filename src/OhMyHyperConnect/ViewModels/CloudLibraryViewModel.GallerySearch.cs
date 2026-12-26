using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    // 云端智能搜索的范围固定为整个相册库，不能把结果标成当前相册或仅视频。
    internal bool SupportsGallerySearch => Service == CloudService.Gallery && _albumId == null &&
        Library?.SupportsGallerySearch == true && Page != null && !ViewToken.IsCancellationRequested;

    internal string? SearchScopeFor(CloudLibraryQuery query)
    {
        if (query.GallerySuggestion is { } suggestion)
            return $"智能搜索 · {suggestion.Category} · {suggestion.Title}";
        return Service == CloudService.Gallery && !query.UseGalleryDates ? GalleryScope : PageSearchScope;
    }

    internal sealed record GallerySuggestions(IReadOnlyList<CloudGallerySuggestion> Items, string Message);

    internal async Task<GallerySuggestions> GetGallerySuggestionsAsync(string query, CancellationToken cancellationToken)
    {
        if (!SupportsGallerySearch || IsBusy || Library is not { } library)
            return new GallerySuggestions([], "请返回相册后重新搜索。");
        _work.RemoveAll(task => task.IsCompleted);
        var reading = ReadGallerySuggestionsAsync(library, query, cancellationToken);
        _work.Add(reading);
        try { return await reading; }
        finally { _work.Remove(reading); }
    }

    private async Task<GallerySuggestions> ReadGallerySuggestionsAsync(CloudLibrary library, string query,
        CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ViewToken, cancellationToken);
        var token = request.Token;
        try
        {
            await WaitForLibraryRequestAsync(token);
            var result = await Task.Run(() => library.GetGallerySuggestionsAsync(query, token), token);
            token.ThrowIfCancellationRequested();
            var message = result.Items.Count == 0 ? "没有匹配的候选。" : "选择一项查看照片和视频。";
            if (result.RestrictedCount > 0) message += $" {result.RestrictedCount} 项访问受限。";
            if (result.InvalidCount > 0) message += $" {result.InvalidCount} 项暂不支持。";
            return new GallerySuggestions(result.Items, message);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return new GallerySuggestions([], "已取消搜索。");
        }
        catch (Exception error)
        {
            var message = error switch
            {
                CloudGallerySearchException => error.Message,
                InvalidDataException => "相册候选信息不完整，请稍后重试。",
                _ => FailureMessage(error, CloudService.Gallery)
            };
            return new GallerySuggestions([], message);
        }
    }

    internal void SearchGallery(CloudGallerySuggestion suggestion)
    {
        if (SupportsGallerySearch && IsIdle)
            SearchPages(new CloudLibraryQuery(GallerySuggestion: suggestion));
    }

    private async Task<CloudServicePage> ReadGallerySearchPageAsync(CloudLibrary library,
        CloudGallerySuggestion suggestion, CloudServicePage? previous, CancellationToken token)
    {
        if (!SupportsGallerySearch || Library != library) throw new CloudItemAccessException();
        var view = ViewToken;
        try
        {
            return await Task.Run(() => library.ListGallerySearchAsync(suggestion, previous, token), token);
        }
        finally
        {
            // 首次读取包含 result 和 image/list 两次请求，后续普通查找和保存也要留出间隔。
            if (previous == null && !view.IsCancellationRequested)
                _nextLibraryRequest = Environment.TickCount64 + LibraryRequestIntervalMs;
        }
    }
}
