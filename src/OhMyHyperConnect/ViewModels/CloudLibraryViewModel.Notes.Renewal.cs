using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    // 票据续期会同时使这一页的原对象失效。单篇拒绝仍按撤权处理。
    private bool NeedsNoteReload(CloudLibrary library, CloudServicePage page) =>
        Service == CloudService.Notes && !ViewToken.IsCancellationRequested && !library.Lifetime.IsCancellationRequested &&
        ReferenceEquals(Library, library) && ReferenceEquals(Page, page) && page.Items.Count > 0 &&
        library.ReviewNotes(page).Items.Count == 0;

    private static CloudServiceItem? MatchingNote(CloudServicePage page, CloudServiceItem selected)
    {
        // 同一登录内也不能仅凭 ID 继续旧操作。核对标题、摘要、时间、保护状态和文件夹，
        // 后续请求只能使用新列表返回的唯一原对象。
        CloudServiceItem? match = null;
        foreach (var item in page.Items)
        {
            if (item.Id != selected.Id) continue;
            if (match != null || item != selected) return null;
            match = item;
        }
        return match;
    }

    private bool TryReloadForReading(CloudLibrary library, CloudServicePage page, CloudServiceItem item)
    {
        if (IsBusy || !IsCurrentNote(library, page, item) || !NeedsNoteReload(library, page)) return false;
        Start(async token =>
        {
            var current = await ReloadNotePageAsync(library, page, token);
            token.ThrowIfCancellationRequested();
            var selected = MatchingNote(current, item) ?? throw new InvalidDataException();
            _work.Add(ReadNoteAsync(library, selected, allowReload: false));
        });
        return true;
    }

    private async Task<CloudServicePage> ReloadNotePageAsync(CloudLibrary library, CloudServicePage page,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CloseNote();
        // 核对期间即撤下旧内容，保留原筛选和分页位置。离开页面会取消本次请求。
        Page = new CloudServicePage([], page.NextPage);
        Message = "正在重新核对笔记访问权限…";
        if (PageSearch is { } search)
        {
            try { await SearchPagesAsync(library, search.Query, token); }
            finally
            {
                if (_request?.Token == token) IsSearchingPages = false;
            }
            token.ThrowIfCancellationRequested();
            if (PageSearch is not { } refreshed || ReferenceEquals(refreshed, search) || refreshed.Pages < search.Pages)
                throw new InvalidDataException();
        }
        else
        {
            // 新票据不能复用旧文件夹索引或排除记录。沿连续游标重建至当前页。
            var index = _index;
            if (index >= SearchPageLimit) throw new InvalidDataException();
            for (var i = 0; i < index; i++)
            {
                Message = $"正在重新核对笔记访问权限 · 第 {i + 1}/{index + 1} 页…";
                await WaitForLibraryRequestAsync(token);
                var cursor = _pages[i];
                var prior = await Task.Run(() => library.ListAsync(CloudService.Notes, null, cursor, token), token);
                token.ThrowIfCancellationRequested();
                if (prior.NextPage != _pages[i + 1]) throw new InvalidDataException();
            }
            await WaitForLibraryRequestAsync(token);
            await LoadAsync(library, index, _pages[index], token);
        }

        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(Library, library) || Service != CloudService.Notes || Page is not { } current)
            throw new InvalidDataException();
        return current;
    }
}
