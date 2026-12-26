// 独立实现。相册智能搜索的分页和限流行为参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.7、9）。
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string GallerySearchPath = "/gallery/user/search";
    private const string GalleryResultPath = "/gallery/user/result";
    private const string GalleryImageListPath = "/gallery/user/image/list";
    private const int GallerySearchPageSize = 100;
    private long _nextGalleryRequest;
    private long _galleryBlockedUntil;

    private sealed record GalleryContinuation(CloudGallerySuggestion Suggestion, string Arguments, long Position,
        ImmutableDictionary<string, bool> Visibility, int RemainingCharacters)
    {
        public override string ToString() => nameof(GalleryContinuation);
    }

    private readonly ConditionalWeakTable<CloudServicePage, GalleryContinuation> _galleryContinuations = new();

    public Task<CloudServicePage> ListGallerySearchAsync(CloudGallerySuggestion suggestion, CloudServicePage? previous,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        if (!_gallerySuggestionQueries.TryGetValue(session, out var queries) ||
            !queries.TryGetValue(suggestion, out var selected))
            throw new CloudItemAccessException();

        GalleryContinuation cursor;
        if (previous == null)
        {
            var result = await ReadGallerySearchDataAsync(GalleryResultPath,
                $"userId={session.UserId}&{selected.Arguments}", token).ConfigureAwait(false);
            var list = GalleryImageList(result, session.UserId, selected, token);
            if (list == null) return new CloudServicePage([]);
            cursor = new GalleryContinuation(suggestion, list.Arguments, 0,
                ImmutableDictionary<string, bool>.Empty, 1024 * 1024);
        }
        else
        {
            if (!_galleryContinuations.TryGetValue(previous, out var continuation) ||
                !ReferenceEquals(continuation.Suggestion, suggestion)) throw new CloudItemAccessException();
            cursor = continuation;
        }

        var parameters = FormattableString.Invariant(
            $"userId={session.UserId}&{cursor.Arguments}&accuracyMode=high&pos={cursor.Position}&num={GallerySearchPageSize}");
        var data = await ReadGallerySearchDataAsync(GalleryImageListPath, parameters, token).ConfigureAwait(false);
        var next = NextGalleryPosition(data, cursor.Position);
        if (!data.TryGetProperty("galleries", out var rows))
            return next == null ? new CloudServicePage([]) : throw IncompleteList();
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > GallerySearchPageSize ||
            next != null && rows.GetArrayLength() == 0) throw IncompleteList();

        var page = ParseGalleryRows(rows, false, null, next?.ToString(CultureInfo.InvariantCulture), token);
        // 可见条目跨页重复时交给既有查找逻辑核对元数据。若另一份已删除或受限，整次读取失效。
        var visible = page.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var visibility = cursor.Visibility.ToBuilder();
        var remaining = cursor.RemainingCharacters;
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (Field(row, "id") is not { } id) continue;
            var accessible = visible.Remove(CheckedId(id));
            if (visibility.TryGetValue(id, out var previousAccess))
            {
                if (accessible != previousAccess) throw new CloudItemAccessException();
                continue;
            }
            remaining -= id.Length;
            if (remaining < 0 || visibility.Count >= 10_000) throw IncompleteList();
            visibility.Add(id, accessible);
        }
        token.ThrowIfCancellationRequested();
        var current = _session ?? throw new CloudLoginRequiredException();
        if (current.UserId != session.UserId) throw new CloudItemAccessException();
        // 本次只读请求可能触发同账号续期。仅将本次已核验的选择交给续期后的会话。
        if (!ReferenceEquals(current, session))
            _gallerySuggestionQueries.GetOrCreateValue(current).GetValue(suggestion, _ => selected);
        if (next is { } position)
            _galleryContinuations.Add(page, cursor with
            {
                Position = position, Visibility = visibility.ToImmutable(), RemainingCharacters = remaining
            });
        return page;
    }, cancellationToken);

    private GalleryParameters? GalleryImageList(JsonElement result, string userId, GalleryParameters selected,
        CancellationToken token)
    {
        GalleryParameters? fallback = null;
        foreach (var section in GallerySections(result))
        {
            token.ThrowIfCancellationRequested();
            if (section.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            if (Field(section, "type") != "imageList") continue;
            if (IsRemovedGalleryEntry(section) || IsRestrictedGalleryEntry(section))
                throw new CloudItemAccessException();
            var list = GalleryLinkParameters(Required(section, "dataUrl"), userId, selected);
            if (list.Accuracy == "high") return list;
            if (list.Accuracy == null) fallback ??= list;
        }
        return fallback;
    }

    private static long? NextGalleryPosition(JsonElement data, long current)
    {
        var finished = GalleryFlag(data, "isLastPage") ?? throw IncompleteList();
        if (finished) return null;
        var next = Number(Required(data, "nextPos"));
        return next > current && next <= int.MaxValue ? next : throw IncompleteList();
    }

    private async Task<JsonElement> ReadGallerySearchDataAsync(string path, string arguments, CancellationToken token)
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var request = FormattableString.Invariant($"{path}?ts={now}&clientVersion=a&language=b&{arguments}");
        var data = await ReadServiceDataAsync(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_session?.UserId != session.UserId || IsRemovedGalleryEntry(data) || IsRestrictedGalleryEntry(data))
            throw new CloudItemAccessException();
        return data;
    }

    // 在 CloudDataAsync 发送前限速，覆盖搜索、日期、回收站、原件及凭据续期后的重读。
    private async Task WaitForGalleryRequestAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long delay;
            lock (_state)
            {
                var now = Environment.TickCount64;
                if (now < _galleryBlockedUntil)
                    throw new CloudGallerySearchException("相册请求过于频繁，请稍后再试。");
                delay = _nextGalleryRequest - now;
                if (delay <= 0)
                {
                    _nextGalleryRequest = now + 3000;
                    return;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(delay), token).ConfigureAwait(false);
        }
    }

    private CloudGallerySearchException BlockGalleryRequests()
    {
        lock (_state) _galleryBlockedUntil = Environment.TickCount64 + 5 * 60 * 1000;
        return new CloudGallerySearchException("相册请求过于频繁，请 5 分钟后再试。");
    }
}
