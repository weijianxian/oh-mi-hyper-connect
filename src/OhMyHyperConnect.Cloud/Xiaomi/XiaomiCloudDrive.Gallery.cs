// 独立实现。相册只读协议参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.2、4.4、4.8、5.1）。
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const int GalleryPageSize = 30;

    // 仅列表返回的原对象能领取签名地址。续期允许沿用，退出再登录后即使账号相同也要重新列举。
    private readonly ConditionalWeakTable<CloudServiceItem, GallerySource> _gallerySources = new();

    private sealed record GallerySource(string UserId, CancellationToken Lifetime, string? Thumbnail, string? Preview)
    {
        public override string ToString() => nameof(GallerySource);
    }

    private GallerySource? CurrentGallerySource(CloudServiceItem item) =>
        _gallerySources.TryGetValue(item, out var source) && source.UserId == _session?.UserId &&
        source.Lifetime == _lifetime.Token ? source : null;

    private static bool IsPrivateAlbum(string? id) => id?.TrimStart('0') == "1000";

    private static bool IsRestrictedGalleryEntry(JsonElement entry) =>
        IsPrivateServiceEntry(entry) ||
        IsPrivateAlbum(Field(entry, "albumId")) || IsPrivateAlbum(Field(entry, "groupId")) ||
        IsProtectedEntry(entry, out var storage) ||
        storage.ValueKind == JsonValueKind.Object && IsPrivateServiceEntry(storage);

    private static bool IsRemovedGalleryEntry(JsonElement entry) =>
        IsRemoved(entry) || string.Equals(Field(entry, "status"), "temp", StringComparison.OrdinalIgnoreCase);

    public Task<CloudServicePage> ListGalleryAsync(bool albums, string? albumId, string? page,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var index = Number(page ?? "0");
            if (index > int.MaxValue) throw InvalidResponse();
            if (IsPrivateAlbum(albumId)) throw new CloudItemAccessException();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var query = FormattableString.Invariant($"ts={now}&pageNum={index}&pageSize={GalleryPageSize}");
            var path = albums
                ? $"/gallery/user/album/list?{query}&isShared=false&numOfThumbnails=1"
                : $"/gallery/user/galleries?{query}";
            if (!albums && albumId is not null)
                path += albumId == "videos" ? "&onlyVideo=true" : "&albumId=" + CheckedId(albumId);

            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            if (IsRestrictedGalleryEntry(data)) throw new CloudItemAccessException();
            var userId = _session?.UserId ?? throw new CloudLoginRequiredException();
            if (!data.TryGetProperty("isLastPage", out var last) ||
                last.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InvalidResponse();
            var more = !last.GetBoolean();
            if (!data.TryGetProperty(albums ? "albums" : "galleries", out var rows))
                return more ? throw IncompleteList() : new CloudServicePage([]);
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > GalleryPageSize ||
                more && (rows.GetArrayLength() == 0 || index == int.MaxValue))
                throw IncompleteList();

            var items = new List<CloudServiceItem>(rows.GetArrayLength());
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var protectedCount = 0;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                if (IsRemovedGalleryEntry(row)) continue;
                if (IsRestrictedGalleryEntry(row) || albums && IsPrivateAlbum(Field(row, "id")))
                {
                    protectedCount++;
                    continue;
                }
                if (Field(row, "userId") is { } owner && owner != userId ||
                    !albums && albumId is not (null or "videos") &&
                    Field(row, "groupId") is { } group && group != albumId)
                    throw InvalidResponse();

                var item = ParseGalleryItem(row, albums);
                if (item.Id == "0" || !ids.Add(item.Id)) throw InvalidResponse();
                var thumbnail = albums ? AlbumCover(row) : GalleryThumbnail(row, "thumbnailInfo");
                var preview = albums ? null : GalleryThumbnail(row, "bigThumbnailInfo");
                _gallerySources.Add(item, new GallerySource(userId, _lifetime.Token, thumbnail, preview));
                items.Add(item);
            }
            return new CloudServicePage(items, more ? (index + 1).ToString(CultureInfo.InvariantCulture) : null,
                protectedCount);
        }, cancellationToken);

    private static CloudServiceItem ParseGalleryItem(JsonElement row, bool album)
    {
        var id = CheckedId(album && Field(row, "albumId") is { } albumId ? albumId : Required(row, "id"));
        var name = album && Field(row, "name") is { } albumName ? albumName : Required(row, "fileName");
        if (string.IsNullOrWhiteSpace(name)) throw InvalidResponse();
        var modified = album ? ServiceTime(row, "lastUpdateTime")
            : ServiceTime(row, "sortTime", "dateTaken", "dateModified", "createTime");
        if (album)
        {
            var description = Field(row, "mediaCount") is { } count ? $"{Number(count)} 项" : null;
            return new CloudServiceItem(id, name, modified, Description: description);
        }

        var type = Required(row, "type");
        if (type is not ("image" or "video")) throw InvalidResponse();
        return new CloudServiceItem(id, name, modified, Number(Required(row, "size")), Sha1(row),
            IsVideo: type == "video");
    }

    private static string? AlbumCover(JsonElement row)
    {
        if (!row.TryGetProperty("thumbnails", out var covers) || covers.ValueKind != JsonValueKind.Array ||
            covers.GetArrayLength() == 0 || covers[0].ValueKind != JsonValueKind.Object)
            return null;
        var cover = covers[0];
        return IsRestrictedGalleryEntry(cover) || IsRemovedGalleryEntry(cover) ? null : Field(cover, "url");
    }

    private static string? GalleryThumbnail(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var info) || info.ValueKind != JsonValueKind.Object ||
            info.TryGetProperty("isUrl", out var flag) && flag.ValueKind != JsonValueKind.True ||
            IsRestrictedGalleryEntry(info) || IsRemovedGalleryEntry(info))
            return null;
        return Field(info, "data");
    }

    public Task<byte[]?> GetThumbnailAsync(CloudServiceItem item, bool large, CancellationToken cancellationToken) =>
        ExecuteAsync<byte[]?>(async token =>
        {
            var source = CurrentGallerySource(item);
            var address = large ? source?.Preview ?? source?.Thumbnail : source?.Thumbnail;
            if (string.IsNullOrEmpty(address)) return null;
            return await ReadGalleryStorageAsync(address, large ? 8 * 1024 * 1024 : 2 * 1024 * 1024, token)
                .ConfigureAwait(false);
        }, cancellationToken);

    private static Uri GalleryStorageUri(string address)
    {
        var uri = Https(address);
        if (uri.IdnHost is Service or "cn.i.mi.com" || InDomain(uri, AccountHost) ||
            !StorageDomains.Any(domain => InDomain(uri, domain)))
            throw new InvalidDataException("小米相册存储节点不受信任。");
        return uri;
    }

    // 缩略图和 JSONP 都由地址自身授权。存储节点拒绝访问只影响这一项。
    private async Task<byte[]> ReadGalleryStorageAsync(string address, int limit, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            var uri = GalleryStorageUri(address);
            using var response = await SendAsync(uri, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                    throw InvalidResponse();
                address = next.AbsoluteUri;
                continue;
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new CloudItemAccessException();
            RequireOk(response);
            return await ReadLimitedAsync(response.Content, limit, timeout.Token).ConfigureAwait(false);
        }
        throw new InvalidDataException("小米相册存储节点跳转次数过多。");
    }

    public Task DownloadGalleryAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("请指定可写入的目标流。", nameof(destination));
        return ExecuteAsync(async token =>
        {
            var source = CurrentGallerySource(item) ?? throw new CloudItemAccessException();
            if (item.Size is not { } size || item.Sha1 is not { } hash)
                throw new InvalidDataException("相册原件缺少长度或 SHA-1 校验信息。");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant($"/gallery/storage?ts={now}&id={CheckedId(item.Id)}&callBack=download");
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            VerifyGalleryStorage(data, item, source.UserId);
            var bytes = await ReadGalleryStorageAsync(Required(data, "url"), 64 * 1024, token).ConfigureAwait(false);
            var payload = ParseGalleryCallback(bytes);
            VerifyGalleryStorage(payload, item, source.UserId);
            var uri = GalleryStorageUri(Property(payload, "url", JsonValueKind.String).GetString()!);
            var meta = Property(payload, "meta", JsonValueKind.String).GetString();
            if (string.IsNullOrWhiteSpace(meta) || meta.Any(char.IsControl)) throw InvalidResponse();
            return await DownloadContentAsync(uri, size, hash, destination, token, meta).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static void VerifyGalleryStorage(JsonElement data, CloudServiceItem item, string userId)
    {
        var code = Field(data, "code");
        if (IsRestrictedGalleryEntry(data) || code is "401" or "403")
            throw new CloudItemAccessException();
        if (IsRemovedGalleryEntry(data) || code is not (null or "0") ||
            Field(data, "userId") is { } owner && owner != userId ||
            Field(data, "id") is { } id && id != item.Id ||
            Field(data, "size") is { } size && Number(size) != item.Size ||
            Sha1(data) is { } hash && !hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
    }

    private static JsonElement ParseGalleryCallback(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> whitespace = " \t\r\n"u8;
        ReadOnlySpan<byte> prefix = "download("u8;
        var body = bytes.Trim(whitespace);
        if (body.EndsWith(";"u8)) body = body[..^1].TrimEnd(whitespace);
        if (!body.StartsWith(prefix) || !body.EndsWith(")"u8)) throw InvalidResponse();
        try
        {
            var payload = JsonElement.Parse(body[prefix.Length..^1], new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowDuplicateProperties = false
            });
            return payload.ValueKind == JsonValueKind.Object ? payload : throw InvalidResponse();
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }
}
