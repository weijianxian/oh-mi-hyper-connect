// 独立实现。日期索引与自然日区间参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.1、4.2）。
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudGalleryDates
{
    private const string GalleryTimelinePath = "/gallery/user/timeline";
    private const string GalleryDateListPath = "/gallery/user/galleries";

    private sealed record GalleryDateCursor(CloudGalleryDateRange Range, int Index,
        ImmutableDictionary<string, bool> Visibility);

    private readonly ConditionalWeakTable<XiaomiDriveSession, ConditionalWeakTable<CloudServicePage, GalleryDateCursor>>
        _galleryDateCursors = new();

    public Task<IReadOnlyList<CloudGalleryDay>> GetGalleryTimelineAsync(string? albumId,
        CancellationToken cancellationToken) => ExecuteAsync<IReadOnlyList<CloudGalleryDay>>(async token =>
    {
        var data = await ReadGalleryDateDataAsync(GalleryTimelinePath, albumId, "", token).ConfigureAwait(false);
        // 空相册只返回索引信息，不含 dayCount。
        if (!data.TryGetProperty("dayCount", out var counts)) return [];
        if (counts.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        var days = new List<CloudGalleryDay>();
        foreach (var entry in counts.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (days.Count >= CloudLibrary.GalleryTimelineLimit)
                throw new CloudGallerySearchException("云端日期过多，请使用跨页查找指定起止日期。");
            var key = entry.Name;
            if (key.Length != 8 || !key.All(char.IsAsciiDigit) ||
                !DateOnly.TryParseExact(key, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw InvalidResponse();
            var count = entry.Value.ValueKind switch
            {
                JsonValueKind.Number => entry.Value.GetRawText(),
                JsonValueKind.String => entry.Value.GetString(),
                _ => null
            };
            if (count is not { Length: > 0 and <= 10 } || !count.All(char.IsAsciiDigit) ||
                !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw InvalidResponse();
            days.Add(new CloudGalleryDay(day, number));
        }
        return days.AsReadOnly();
    }, cancellationToken);

    public Task<CloudServicePage> ListGalleryDatesAsync(CloudGalleryDateRange range, CloudServicePage? previous,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        if (range.Start > range.End) throw new CloudGallerySearchException("结束日期不能早于开始日期。");
        GalleryDateCursor cursor;
        if (previous == null)
            cursor = new GalleryDateCursor(range, 0, ImmutableDictionary<string, bool>.Empty);
        else
        {
            if (!_galleryDateCursors.TryGetValue(session, out var pages) ||
                !pages.TryGetValue(previous, out var next) || !ReferenceEquals(next.Range, range))
                throw new CloudItemAccessException();
            cursor = next;
        }

        var query = FormattableString.Invariant(
            $"&startDate={range.Start:yyyyMMdd}&endDate={range.End:yyyyMMdd}&pageNum={cursor.Index}&pageSize={GalleryPageSize}");
        var data = await ReadGalleryDateDataAsync(GalleryDateListPath, range.AlbumId, query, token).ConfigureAwait(false);
        var more = !(GalleryFlag(data, "isLastPage") ?? throw InvalidResponse());
        if (Field(data, "pageNum") is { } number && Number(number) != cursor.Index)
            throw InvalidResponse();
        if (!data.TryGetProperty("galleries", out var rows))
            return more ? throw IncompleteList() : new CloudServicePage([]);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > GalleryPageSize ||
            more && rows.GetArrayLength() == 0) throw IncompleteList();

        var nextPage = more ? (cursor.Index + 1).ToString(CultureInfo.InvariantCulture) : null;
        var page = ParseGalleryRows(rows, false, range.AlbumId, nextPage, token);
        var visibility = CheckGalleryDateRows(rows, page, cursor, token);
        token.ThrowIfCancellationRequested();
        var current = _session ?? throw new CloudLoginRequiredException();
        if (current.UserId != session.UserId) throw new CloudItemAccessException();
        if (more && cursor.Index + 1 < CloudLibrary.GalleryDatePageLimit)
            _galleryDateCursors.GetOrCreateValue(current).Add(page,
                new GalleryDateCursor(range, cursor.Index + 1, visibility));
        return page;
    }, cancellationToken);

    private static ImmutableDictionary<string, bool> CheckGalleryDateRows(JsonElement rows, CloudServicePage page,
        GalleryDateCursor cursor, CancellationToken token)
    {
        var range = cursor.Range;
        var visible = page.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var visibility = cursor.Visibility.ToBuilder();
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (Field(row, "id") is not { } id) continue;
            if (!ids.Add(CheckedId(id))) throw new CloudItemAccessException();
            var accessible = visible.Contains(id);
            // 后续页的删除或撤权也适用于先前同 ID 的条目。
            if (visibility.TryGetValue(id, out var known) && known != accessible)
                throw new CloudItemAccessException();
            visibility[id] = accessible;
            if (!accessible) continue;
            // 普通列表允许使用其他时间展示。服务端按 sortTime 分天，区间查询只接受该字段。
            if (!range.Contains(ServiceTime(row, "sortTime")) ||
                range.AlbumId == "videos" && Field(row, "type") != "video" ||
                range.AlbumId is not (null or "videos") && GalleryAlbumId(row, null) != range.AlbumId)
                throw new CloudGallerySearchException("云端返回的内容与所选日期或相册不符，请刷新后重试。");
        }
        if (page.Items.Count == 0 && page.NextPage != null && ids.Count > 0 &&
            visibility.Count == cursor.Visibility.Count)
            throw new CloudGallerySearchException("云端重复返回受限或已删除的条目，请缩小日期范围重试。");
        return visibility.ToImmutable();
    }

    private async Task<JsonElement> ReadGalleryDateDataAsync(string path, string? albumId, string query,
        CancellationToken token)
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        if (IsPrivateAlbum(albumId)) throw new CloudItemAccessException();
        var scope = albumId switch
        {
            null => "",
            "videos" => "&onlyVideo=true",
            _ => "&albumId=" + CheckedId(albumId)
        };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var request = FormattableString.Invariant($"{path}?ts={now}{scope}{query}");
        var data = await ReadServiceDataAsync(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_session?.UserId != session.UserId || IsRemovedGalleryEntry(data) || IsRestrictedGalleryEntry(data))
            throw new CloudItemAccessException();
        if (albumId is not (null or "videos")) GalleryAlbumId(data, albumId);
        return data;
    }
}
