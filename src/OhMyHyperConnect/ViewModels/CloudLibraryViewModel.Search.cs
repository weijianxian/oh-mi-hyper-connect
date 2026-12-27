using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

/// <summary>日期包含起止两天。云相册区间按东八区分天，其他筛选沿用本机日期。</summary>
internal sealed record CloudLibraryQuery(string Name = "", DateTimeOffset? From = null, DateTimeOffset? To = null,
    CloudRecordingKind? RecordingKind = null, bool UseCloudTime = false, CloudGallerySuggestion? GallerySuggestion = null)
{
    internal bool UseGalleryDates { get; init; }
    internal bool IsFiltered => Name.Length != 0 || From.HasValue || To.HasValue || RecordingKind.HasValue;

    internal DateTimeOffset? TimeOf(CloudServiceItem item) =>
        UseCloudTime ? item.Modified : item.Recording?.RecordedAt ?? item.Modified;

    internal DateTime? DateOf(CloudServiceItem item) => UseGalleryDates
        ? CloudGalleryDateRange.DayOf(item.Modified)?.ToDateTime(TimeOnly.MinValue)
        : TimeOf(item)?.LocalDateTime.Date;

    internal bool Matches(CloudServiceItem item) => Matches(item, notes: false);

    internal bool Matches(CloudServiceItem item, bool notes)
    {
        if (RecordingKind.HasValue && item.Recording?.Kind != RecordingKind) return false;
        var comparison = notes ? StringComparison.OrdinalIgnoreCase : StringComparison.CurrentCultureIgnoreCase;
        var extra = notes ? item.Description : item.Recording?.Source;
        if (!item.Name.Contains(Name, comparison) && extra?.Contains(Name, comparison) != true) return false;
        if (From == null && To == null) return true;
        if (DateOf(item) is not { } date) return false;
        return (From == null || date >= From.Value.Date) && (To == null || date <= To.Value.Date);
    }
}

internal sealed partial class CloudLibraryViewModel
{
    internal const int SearchPageLimit = 100;
    internal const int SearchItemLimit = 500;
    private const int LibraryRequestIntervalMs = 3000;
    private long _nextLibraryRequest;

    internal sealed record PageSearchResult(CloudLibraryQuery Query, int Pages, string? StopReason);

    // 查找结果独立于原来的页码和游标历史。返回时重新读取原页，避免恢复已撤权的旧副本。
    internal PageSearchResult? PageSearch { get; private set; }

    [ObservableProperty]
    internal partial bool IsSearchingPages { get; private set; }

    internal string? PageSearchScope => Service switch
    {
        CloudService.Notes => "全部笔记",
        CloudService.Recordings => "全部录音",
        CloudService.Gallery => SupportsGalleryDates ? $"{GalleryScope}（日期按东八区）" : GalleryScope,
        _ => null
    };

    internal void SearchPages(CloudLibraryQuery query)
    {
        if (Library is not { } library || PageSearchScope == null ||
            Page == null && Service != CloudService.Notes ||
            query.From?.Date > query.To?.Date) return;
        var useDates = SupportsGalleryDates && query.GallerySuggestion == null &&
            (query.From != null || query.To != null);
        if (query.UseGalleryDates != useDates) query = query with { UseGalleryDates = useDates };
        Start(token => SearchPagesAsync(library, query, token));
    }

    internal void ReturnToOriginalPage()
    {
        if (PageSearch != null) Load(_index, _pages[_index]);
    }

    // 只在 UI 线程预约下一次自动请求。取消后立即重新查找也要遵守间隔。
    private async Task WaitForLibraryRequestAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            var delay = _nextLibraryRequest - now;
            if (delay <= 0)
            {
                _nextLibraryRequest = now + LibraryRequestIntervalMs;
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
        }
    }

    private async Task SearchPagesAsync(CloudLibrary library, CloudLibraryQuery query, CancellationToken token)
    {
        var service = Service;
        var albumId = _albumId;
        var scope = SearchScopeFor(query);
        var notes = service == CloudService.Notes;
        if (notes) CloseNote();
        var matches = new PageMatches(query, service);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        CloudServicePage? previous = null;
        CloudGalleryDateRange? range = null;
        string? reason;
        var pages = 0;
        var requiresVerifiedSearch = false;
        FailedPage = null;
        IsSearchingPages = true;
        while (true)
        {
            Message = notes ? $"正在查找{scope} · 已查 {pages} 页" :
                $"正在查找{scope} · 已查 {pages} 页，匹配 {matches.Count} 项";
            await WaitForLibraryRequestAsync(token);
            CloudServicePage page;
            try
            {
                if (query.UseGalleryDates)
                {
                    range ??= await ResolveGalleryRangeAsync(library, albumId, query, token);
                    if (range == null)
                    {
                        reason = null;
                        break;
                    }
                    page = await Task.Run(() => library.ListGalleryDatesAsync(range, previous, token), token);
                }
                else if (query.GallerySuggestion is { } suggestion)
                    page = await ReadGallerySearchPageAsync(library, suggestion, previous, token);
                else
                    page = await Task.Run(() => library.ListAsync(service, albumId, previous?.NextPage, token), token);
            }
            catch (CloudVerificationRequiredException)
            {
                matches.RequiresVerification = true;
                requiresVerifiedSearch = true;
                reason = $"第 {pages + 1} 页需要验证设备，查找未完成。";
                break;
            }
            catch (Exception error) when (error is CloudItemAccessException or CloudEncryptionException)
            {
                token.ThrowIfCancellationRequested();
                ClearPages();
                throw;
            }

            token.ThrowIfCancellationRequested();
            pages++;
            // 仅预览需要验证时结果本身完整，验证后不必再次遍历所有页面。
            requiresVerifiedSearch |= page.HasLockedGalleryItems;
            reason = matches.Add(page, token);
            if (reason != null || page.NextPage == null) break;
            if (!cursors.Add(page.NextPage))
            {
                reason = "云服务返回了重复的分页游标，查找未完成。";
                break;
            }
            if (pages >= SearchPageLimit)
            {
                reason = $"已达到 {SearchPageLimit} 页上限，仅显示已查页面的结果。";
                break;
            }
            previous = page;
        }

        token.ThrowIfCancellationRequested();
        var result = matches.CreatePage();
        if (service == CloudService.Gallery)
            result = result with
            {
                HasLockedGalleryItems = requiresVerifiedSearch,
                RequiresVerification = requiresVerifiedSearch || result.Items.Any(library.RequiresGalleryPreviewVerification)
            };
        if (notes)
        {
            result = library.ReviewNotes(result);
            if (!ReferenceEquals(PageSearch?.Query, query))
                _resultNoteOptions = new NoteFilter(ByCreated: NoteOptions.ByCreated);
        }
        MediaResult = null;
        PageSearch = new PageSearchResult(query, pages, reason);
        Page = result;
        Message = PageMessage(result);
    }

    private sealed class PageMatches(CloudLibraryQuery query, CloudService service)
    {
        private const string CapacityLimit = "已达到结果容量上限，请缩小查找范围。";
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly OrderedDictionary<string, CloudServiceItem> _matches = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CloudRecordingExclusion> _excludedRecordings = new(StringComparer.Ordinal);
        private long _remainingCharacters = 1024 * 1024;
        private int _protected;
        private int _unsupportedGallery;
        private int _invalid;
        private bool _integrityFailure;

        internal int Count => _matches.Count;
        internal bool RequiresVerification { get; set; }
        private static string ResultLimit => $"已达到 {SearchItemLimit} 个匹配项上限，请缩小查找范围。";

        internal string? Add(CloudServicePage page, CancellationToken token)
        {
            _remainingCharacters -= page.NextPage?.Length ?? 0;
            // 先撤下本页已知冲突的旧项，即使随后达到字符或匹配数量上限。
            if (service == CloudService.Recordings)
                ReviewRecordings(page, token);
            else
            {
                _protected = checked(_protected + page.ProtectedCount);
                _unsupportedGallery = checked(_unsupportedGallery + page.UnsupportedGalleryCount);
                _invalid = checked(_invalid + page.InvalidCount);
            }
            _integrityFailure |= page.HasIntegrityFailure;
            RequiresVerification |= page.RequiresVerification;
            if (_remainingCharacters < 0) return CapacityLimit;
            var before = _seen.Count;
            foreach (var item in page.Items)
            {
                token.ThrowIfCancellationRequested();
                // 只用 ID 排除重复行。元数据或保护标记变化时撤下旧副本，不拼接或重建授权条目。
                if (!_seen.Add(item.Id))
                {
                    RemoveConflictingMatch(item);
                    continue;
                }
                var match = query.Matches(item, service == CloudService.Notes);
                _remainingCharacters -= item.Id.Length;
                if (match)
                    _remainingCharacters -= (long)item.Name.Length + (item.Description?.Length ?? 0) +
                        (item.Sha1?.Length ?? 0) + (item.Note?.FolderId?.Length ?? 0) + (item.Note?.FolderName?.Length ?? 0);
                if (_remainingCharacters < 0) return CapacityLimit;
                if (!match) continue;
                if (Count == SearchItemLimit) return ResultLimit;
                _matches.Add(item.Id, item);
            }
            if (query.UseGalleryDates && page.Items.Count > 0 && _seen.Count == before && page.NextPage != null)
                return "云端返回了重复的日期页面，查找未完成。";
            return Count == SearchItemLimit && page.NextPage != null ? ResultLimit : null;
        }

        private void RemoveConflictingMatch(CloudServiceItem item)
        {
            if (!_matches.TryGetValue(item.Id, out var previous) || previous == item) return;
            _matches.Remove(item.Id);
            if (service == CloudService.Recordings)
                _excludedRecordings[previous.Id] = CloudRecordingExclusion.Invalid;
            else
                _invalid++;
        }

        private void ReviewRecordings(CloudServicePage page, CancellationToken token)
        {
            // 排除表只属于本次查找。无 ID 的行和旧适配器的计数仍按页累加。
            var invalid = page.InvalidCount;
            var restricted = page.ProtectedCount;
            foreach (var (id, reason) in page.RecordingExclusions)
            {
                token.ThrowIfCancellationRequested();
                if (reason == CloudRecordingExclusion.Invalid) invalid--;
                if (reason == CloudRecordingExclusion.Restricted) restricted--;
                if (!_seen.TryGetValue(id, out var knownId))
                {
                    _remainingCharacters -= id.Length;
                    if (_remainingCharacters < 0) continue;
                    knownId = id;
                    _seen.Add(id);
                }
                _matches.Remove(knownId);
                // 受限优先于删除，删除优先于无效，与单页去重一致。
                if (!_excludedRecordings.TryGetValue(knownId, out var previous) ||
                    previous == CloudRecordingExclusion.Invalid || reason == CloudRecordingExclusion.Restricted)
                    _excludedRecordings[knownId] = reason;
            }
            _invalid = checked(_invalid + Math.Max(0, invalid));
            _protected = checked(_protected + Math.Max(0, restricted));

            foreach (var item in page.Items)
            {
                token.ThrowIfCancellationRequested();
                RemoveConflictingMatch(item);
            }
        }

        internal CloudServicePage CreatePage()
        {
            var excluded = _excludedRecordings.Values;
            var restricted = excluded.Count(reason => reason == CloudRecordingExclusion.Restricted);
            var invalid = excluded.Count(reason => reason == CloudRecordingExclusion.Invalid);
            return new CloudServicePage(_matches.Values.ToList(), ProtectedCount: checked(_protected + restricted))
            {
                RequiresVerification = this.RequiresVerification,
                UnsupportedGalleryCount = _unsupportedGallery,
                HasIntegrityFailure = _integrityFailure,
                InvalidCount = checked(_invalid + invalid)
            };
        }
    }
}
