using System.Runtime.CompilerServices;

namespace OhMyHyperConnect.Core.Cloud;

public sealed record CloudGalleryDay(DateOnly Date, int Count);

/// <summary>相册以东八区的自然日分组，起止两天均包含在内。</summary>
public sealed record CloudGalleryDateRange(string? AlbumId, DateOnly Start, DateOnly End)
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public static DateOnly? DayOf(DateTimeOffset? time)
    {
        if (time is not { } value || value.UtcTicks > DateTime.MaxValue.Ticks - Offset.Ticks) return null;
        return DateOnly.FromDateTime(value.ToOffset(Offset).Date);
    }

    public bool Contains(DateTimeOffset? time) => DayOf(time) is { } day && day >= Start && day <= End;
}

/// <summary>可选的云端日期索引与区间查询。日期计数只用于导航，读取原件仍须持有列表原条目。</summary>
public interface ICloudGalleryDates
{
    Task<IReadOnlyList<CloudGalleryDay>> GetGalleryTimelineAsync(string? albumId, CancellationToken cancellationToken);

    Task<CloudServicePage> ListGalleryDatesAsync(CloudGalleryDateRange range, CloudServicePage? previous,
        CancellationToken cancellationToken);
}

public sealed partial class CloudLibrary
{
    public const int GalleryTimelineLimit = 32_768;
    public const int GalleryDatePageLimit = 100;
    private readonly ConditionalWeakTable<CloudServicePage, CloudGalleryDateRange> _galleryDatePages = new();

    public bool SupportsGalleryDates => !Lifetime.IsCancellationRequested && _services is ICloudGalleryDates;

    public Task<IReadOnlyList<CloudGalleryDay>> GetGalleryTimelineAsync(string? albumId,
        CancellationToken cancellationToken) => RunAsync<IReadOnlyList<CloudGalleryDay>>(async token =>
    {
        if (_services is not ICloudGalleryDates dates) throw new CloudItemAccessException();
        var days = await dates.GetGalleryTimelineAsync(albumId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (days.Count > GalleryTimelineLimit) throw new InvalidDataException();
        var ordered = days.OrderByDescending(day => day.Date).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (ordered[i].Date == DateOnly.MinValue || ordered[i].Count <= 0 ||
                i > 0 && ordered[i - 1].Date == ordered[i].Date)
                throw new InvalidDataException();
        }
        return Array.AsReadOnly(ordered);
    }, cancellationToken);

    public Task<CloudServicePage> ListGalleryDatesAsync(CloudGalleryDateRange range, CloudServicePage? previous,
        CancellationToken cancellationToken) => RunAsync(async token =>
    {
        if (_services is not ICloudGalleryDates dates || range.Start > range.End ||
            previous != null && (!_galleryDatePages.TryGetValue(previous, out var owner) ||
                !ReferenceEquals(owner, range)))
            throw new CloudItemAccessException();

        var page = await dates.ListGalleryDatesAsync(range, previous, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page.NextPage != null)
        {
            if (string.IsNullOrWhiteSpace(page.NextPage) || page.NextPage == previous?.NextPage)
                throw new InvalidDataException("相册日期分页未继续，请重新查找。");
            _galleryDatePages.Add(page, range);
        }
        var origin = new Origin(CloudService.Gallery);
        foreach (var item in page.Items)
        {
            token.ThrowIfCancellationRequested();
            if (!range.Contains(item.Modified) || range.AlbumId == "videos" && !item.IsVideo ||
                _items.GetValue(item, _ => origin).Service != CloudService.Gallery)
                throw new InvalidDataException();
        }
        return page;
    }, cancellationToken);
}
