using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

/// <summary>单页筛选与跨页查找使用同一名称和本地日期范围，包含起止两天。</summary>
internal sealed record CloudMediaQuery(string Name = "", DateTimeOffset? From = null, DateTimeOffset? To = null,
    CloudRecordingKind? RecordingKind = null, bool UseCloudTime = false)
{
    internal bool IsFiltered => Name.Length != 0 || From.HasValue || To.HasValue || RecordingKind.HasValue;

    internal DateTimeOffset? TimeOf(CloudServiceItem item) =>
        UseCloudTime ? item.Modified : item.Recording?.RecordedAt ?? item.Modified;

    internal bool Matches(CloudServiceItem item)
    {
        if (RecordingKind.HasValue && item.Recording?.Kind != RecordingKind) return false;
        if (!item.Name.Contains(Name, StringComparison.CurrentCultureIgnoreCase) &&
            item.Recording?.Source?.Contains(Name, StringComparison.CurrentCultureIgnoreCase) != true) return false;
        if (From == null && To == null) return true;
        if (TimeOf(item) is not { } modified) return false;
        var date = modified.LocalDateTime.Date;
        return (From == null || date >= From.Value.Date) && (To == null || date <= To.Value.Date);
    }
}

internal sealed partial class CloudLibraryViewModel
{
    internal const int MediaSearchPageLimit = 100;
    internal const int MediaSearchItemLimit = 500;
    private const int MediaRequestIntervalMs = 3000;
    private long _nextMediaRequest;

    internal sealed record MediaSearchResult(CloudMediaQuery Query, int Pages, string? StopReason);

    // 查找结果独立于原来的页码和游标历史。返回时重新读取原页，避免恢复已撤权的旧副本。
    internal MediaSearchResult? MediaSearch { get; private set; }

    [ObservableProperty]
    internal partial bool IsSearchingMedia { get; private set; }

    internal string? MediaSearchScope => Service switch
    {
        CloudService.Recordings => "全部录音",
        CloudService.Gallery when _albumId == "videos" => "全部视频",
        CloudService.Gallery when _albumId != null => "当前相册",
        CloudService.Gallery => "全部照片和视频",
        _ => null
    };

    internal void SearchMedia(CloudMediaQuery query)
    {
        if (Library is not { } library || Page == null || MediaSearchScope == null ||
            query.From?.Date > query.To?.Date) return;
        Start(token => SearchMediaAsync(library, query, token));
    }

    internal void ReturnToMediaPage()
    {
        if (MediaSearch != null) Load(_index, _pages[_index]);
    }

    // 只在 UI 线程预约下一次自动请求。取消后立即重新查找也要遵守间隔。
    private async Task WaitForMediaRequestAsync(CancellationToken token)
    {
        var delay = _nextMediaRequest - Environment.TickCount64;
        if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
        token.ThrowIfCancellationRequested();
        _nextMediaRequest = Environment.TickCount64 + MediaRequestIntervalMs;
    }

    private async Task SearchMediaAsync(CloudLibrary library, CloudMediaQuery query, CancellationToken token)
    {
        var service = Service;
        var albumId = _albumId;
        var scope = MediaSearchScope;
        var matches = new MediaMatches(query);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        string? reason;
        var pages = 0;
        FailedPage = null;
        IsSearchingMedia = true;
        while (true)
        {
            Message = $"正在查找{scope} · 已查 {pages} 页，匹配 {matches.Count} 项";
            await WaitForMediaRequestAsync(token);
            CloudServicePage page;
            try
            {
                page = await Task.Run(() => library.ListAsync(service, albumId, cursor, token), token);
            }
            catch (CloudVerificationRequiredException)
            {
                matches.RequiresVerification = true;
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
            reason = matches.Add(page, token);
            if (reason != null || page.NextPage == null) break;
            if (!cursors.Add(page.NextPage))
            {
                reason = "云服务返回了重复的分页游标，查找未完成。";
                break;
            }
            if (pages >= MediaSearchPageLimit)
            {
                reason = $"已达到 {MediaSearchPageLimit} 页上限，仅显示已查页面的结果。";
                break;
            }
            cursor = page.NextPage;
        }

        token.ThrowIfCancellationRequested();
        var result = matches.CreatePage();
        MediaResult = null;
        MediaSearch = new MediaSearchResult(query, pages, reason);
        Page = result;
        Message = PageMessage(result);
    }

    private sealed class MediaMatches(CloudMediaQuery query)
    {
        private const string CapacityLimit = "已达到结果容量上限，请缩小查找范围。";
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly OrderedDictionary<string, CloudServiceItem> _matches = new(StringComparer.Ordinal);
        private long _remainingCharacters = 1024 * 1024;
        private int _protected;
        private int _invalid;
        private bool _integrityFailure;

        internal int Count => _matches.Count;
        internal bool RequiresVerification { get; set; }
        private static string ResultLimit => $"已达到 {MediaSearchItemLimit} 个匹配项上限，请缩小查找范围。";

        internal string? Add(CloudServicePage page, CancellationToken token)
        {
            _remainingCharacters -= page.NextPage?.Length ?? 0;
            if (_remainingCharacters < 0) return CapacityLimit;
            _protected = checked(_protected + page.ProtectedCount);
            _invalid = checked(_invalid + page.InvalidCount);
            _integrityFailure |= page.HasIntegrityFailure;
            RequiresVerification |= page.RequiresVerification;
            foreach (var item in page.Items)
            {
                token.ThrowIfCancellationRequested();
                // 只用 ID 排除重复行。元数据或保护标记变化时撤下旧副本，不拼接或重建授权条目。
                if (!_seen.Add(item.Id))
                {
                    if (_matches.TryGetValue(item.Id, out var previous) && previous != item)
                    {
                        _matches.Remove(item.Id);
                        _invalid++;
                    }
                    continue;
                }
                var match = query.Matches(item);
                _remainingCharacters -= item.Id.Length;
                if (match)
                    _remainingCharacters -= (long)item.Name.Length + (item.Description?.Length ?? 0) + (item.Sha1?.Length ?? 0);
                if (_remainingCharacters < 0) return CapacityLimit;
                if (!match) continue;
                if (Count == MediaSearchItemLimit) return ResultLimit;
                _matches.Add(item.Id, item);
            }
            return Count == MediaSearchItemLimit && page.NextPage != null ? ResultLimit : null;
        }

        internal CloudServicePage CreatePage() => new(_matches.Values.ToList(), ProtectedCount: _protected)
        {
            RequiresVerification = this.RequiresVerification,
            HasIntegrityFailure = _integrityFailure,
            InvalidCount = _invalid
        };
    }
}
