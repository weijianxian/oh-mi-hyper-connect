using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    internal bool SupportsGalleryDates => Service == CloudService.Gallery && Library?.SupportsGalleryDates == true &&
        Page != null && !ViewToken.IsCancellationRequested;

    internal string GalleryScope => _albumId switch
    {
        null => "全部照片和视频",
        "videos" => "全部视频",
        _ => "当前相册"
    };

    internal sealed record GalleryTimeline(IReadOnlyList<CloudGalleryDay> Days, string? Message = null);

    internal async Task<GalleryTimeline> GetGalleryTimelineAsync(CancellationToken cancellationToken)
    {
        if (!SupportsGalleryDates || IsBusy || Library is not { } library)
            return new GalleryTimeline([], "请返回相册后重新打开日期列表。");
        var page = Page;
        var albumId = _albumId;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ViewToken, cancellationToken);
        var token = request.Token;
        _work.RemoveAll(task => task.IsCompleted);
        var reading = ReadAsync();
        _work.Add(reading);
        try { return await reading; }
        finally { _work.Remove(reading); }

        async Task<GalleryTimeline> ReadAsync()
        {
            try
            {
                await WaitForLibraryRequestAsync(token);
                var days = await Task.Run(() => library.GetGalleryTimelineAsync(albumId, token), token);
                token.ThrowIfCancellationRequested();
                return new GalleryTimeline(days, days.Count == 0 ? "暂无可定位的日期。" : null);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return new GalleryTimeline([], "已取消获取日期。");
            }
            catch (Exception error)
            {
                var message = FailureMessage(error, CloudService.Gallery);
                if (error is (CloudItemAccessException or CloudEncryptionException) &&
                    ReferenceEquals(Page, page) && Library == library && IsIdle)
                {
                    ClearPages();
                    IsError = true;
                    Message = message;
                }
                return new GalleryTimeline([], message);
            }
        }
    }

    internal void SearchGalleryDay(CloudGalleryDay day)
    {
        if (!SupportsGalleryDates || IsBusy) return;
        // 日期选择器保留日历上的年月日，不能先将东八区零点换算成本机时刻。
        var date = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
        SearchPages(new CloudLibraryQuery(From: date, To: date));
    }

    private async Task<CloudGalleryDateRange?> ResolveGalleryRangeAsync(CloudLibrary library, string? albumId,
        CloudLibraryQuery query, CancellationToken token)
    {
        DateOnly? start = query.From is { } from ? DateOnly.FromDateTime(from.Date) : null;
        DateOnly? end = query.To is { } to ? DateOnly.FromDateTime(to.Date) : null;
        if (start == null || end == null)
        {
            // 云端日期必须成对传入。单边查找用当前范围实际存在的最早或最晚一天补齐。
            Message = $"正在获取{GalleryScope}的日期范围…";
            var days = await Task.Run(() => library.GetGalleryTimelineAsync(albumId, token), token);
            token.ThrowIfCancellationRequested();
            if (days.Count == 0) return null;
            start ??= days[^1].Date;
            end ??= days[0].Date;
            if (start > end) return null;
            Message = $"正在查找{GalleryScope} · {start:yyyy/M/d} 至 {end:yyyy/M/d}（东八区）";
            await WaitForLibraryRequestAsync(token);
        }
        return new CloudGalleryDateRange(albumId, start.Value, end.Value);
    }
}
