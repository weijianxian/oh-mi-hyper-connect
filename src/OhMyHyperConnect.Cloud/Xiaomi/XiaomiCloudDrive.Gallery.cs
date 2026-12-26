// 独立实现。相册只读协议参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.2、4.4、4.8、5.1）。
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const int GalleryPageSize = 30;

    // 仅列表返回的原对象能领取签名地址。续期允许沿用，退出再登录后即使账号相同也要重新列举。
    private readonly ConditionalWeakTable<CloudServiceItem, GallerySource> _gallerySources = new();

    private sealed record GallerySource(string UserId, CancellationToken Lifetime, CloudService Service,
        string? AlbumId, GalleryImage? Thumbnail, GalleryImage? Preview)
    {
        public override string ToString() => nameof(GallerySource);
    }

    private sealed record GalleryImage(string Address, JsonElement ProtectedEntry)
    {
        public override string ToString() => nameof(GalleryImage);
    }

    private GallerySource? CurrentGallerySource(CloudServiceItem item) =>
        _gallerySources.TryGetValue(item, out var source) && source.UserId == _session?.UserId &&
        source.Lifetime == _lifetime.Token ? source : null;

    private static bool IsPrivateAlbum(string? id) => id?.Trim().TrimStart('0') == "1000";

    private static bool InPrivateAlbum(JsonElement entry) =>
        IsPrivateAlbum(Field(entry, "albumId")) || IsPrivateAlbum(Field(entry, "groupId")) ||
        Field(entry, "albumType")?.ToLowerInvariant() is "private" or "secret" or "hidden";

    private static bool IsEncryptedMedia(JsonElement entry)
    {
        if (!entry.TryGetProperty("isEncryptMedia", out var encrypted)) return false;
        if (encrypted.ValueKind is JsonValueKind.True or JsonValueKind.False) return encrypted.GetBoolean();
        if (encrypted.ValueKind is JsonValueKind.Number or JsonValueKind.String)
        {
            if (Field(entry, "isEncryptMedia") is "1" or "true") return true;
            if (Field(entry, "isEncryptMedia") is "0" or "false") return false;
        }
        throw new CloudEncryptionException(isUnconfirmed: true);
    }

    private bool IsRestrictedGalleryEntry(JsonElement entry, bool allowRecordEnvelope = false)
    {
        if (!CheckServiceAccess(entry, skipRestricted: true, allowRecordEnvelope: allowRecordEnvelope) ||
            InPrivateAlbum(entry) || IsEncryptedMedia(entry) && !allowRecordEnvelope)
            return true;
        if (!entry.TryGetProperty("storage", out var storage) || storage.ValueKind == JsonValueKind.Null)
            return false;
        return InPrivateAlbum(storage) || IsRemovedGalleryEntry(storage) || IsEncryptedMedia(storage);
    }

    private static bool IsRemovedGalleryEntry(JsonElement entry) =>
        IsRemoved(entry) || string.Equals(Field(entry, "status"), "temp", StringComparison.OrdinalIgnoreCase) ||
        PrivateFlag(entry, "isDeleted") || PrivateFlag(entry, "deleted");

    private static string? GalleryAlbumId(JsonElement entry, string? expected)
    {
        var album = Field(entry, "albumId");
        var group = Field(entry, "groupId");
        if (expected != null && (album != null && album != expected || group != null && group != expected))
            throw InvalidResponse();
        return expected ?? group ?? album;
    }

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
            if (IsRemovedGalleryEntry(data) || IsRestrictedGalleryEntry(data)) throw new CloudItemAccessException();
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
            var requiresVerification = false;
            var hasIntegrityFailure = false;
            var service = albums ? CloudService.Albums : CloudService.Gallery;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                if (IsRemovedGalleryEntry(row)) continue;
                if (IsRestrictedGalleryEntry(row, allowRecordEnvelope: true) ||
                    albums && IsPrivateAlbum(Field(row, "id")))
                {
                    protectedCount++;
                    continue;
                }
                var group = albums ? null : GalleryAlbumId(row, albumId == "videos" ? null : albumId);
                try
                {
                    using var record = HasRecordEnvelope(row) ? OpenRecord(service, row) : null;
                    // 有的媒体只在详情中提供信封。仍须走受保护原件的分块接口。
                    var isProtected = record != null || IsEncryptedMedia(row);
                    var item = ParseGalleryItem(row, albums) with { IsProtected = isProtected };
                    if (item.Id == "0" || !ids.Add(item.Id)) throw InvalidResponse();
                    var thumbnail = albums ? AlbumCover(row, item.Id, isProtected) :
                        GalleryThumbnail(row, "thumbnailInfo", item.Id, group, isProtected);
                    var preview = albums ? null :
                        GalleryThumbnail(row, "bigThumbnailInfo", item.Id, group, isProtected);
                    _gallerySources.Add(item, new GallerySource(userId, _lifetime.Token, service, group,
                        thumbnail, preview));
                    items.Add(item);
                }
                catch (CloudVerificationRequiredException)
                {
                    protectedCount++;
                    requiresVerification = true;
                }
                catch (CloudContentIntegrityException)
                {
                    protectedCount++;
                    hasIntegrityFailure = true;
                }
            }
            return new CloudServicePage(items, more ? (index + 1).ToString(CultureInfo.InvariantCulture) : null,
                protectedCount)
            {
                RequiresVerification = requiresVerification,
                HasIntegrityFailure = hasIntegrityFailure
            };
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

    private GalleryImage? AlbumCover(JsonElement row, string albumId, bool isProtected)
    {
        if (!row.TryGetProperty("thumbnails", out var covers) || covers.ValueKind != JsonValueKind.Array ||
            covers.GetArrayLength() == 0 || covers[0].ValueKind != JsonValueKind.Object)
            return null;
        return GalleryImageSource(covers[0], "url", null, albumId, isProtected);
    }

    private GalleryImage? GalleryThumbnail(JsonElement row, string key, string id, string? albumId, bool isProtected)
    {
        if (!row.TryGetProperty(key, out var info) || info.ValueKind != JsonValueKind.Object) return null;
        return GalleryImageSource(info, "data", id, albumId, isProtected);
    }

    private GalleryImage? GalleryImageSource(JsonElement info, string addressField, string? mediaId,
        string? albumId, bool isProtected)
    {
        if (IsRemovedGalleryEntry(info) || IsRestrictedGalleryEntry(info, allowRecordEnvelope: true) ||
            info.TryGetProperty("isUrl", out var flag) && flag.ValueKind != JsonValueKind.True ||
            Field(info, addressField) is not { Length: > 0 } address)
            return null;
        if (mediaId != null && Field(info, "id") is { } id && id != mediaId) throw InvalidResponse();
        GalleryAlbumId(info, albumId);

        // 封面、小图和大图各自授权。原件信封不能证明缩略图的来源或解密参数。
        if (!HasRecordEnvelope(info))
            return isProtected || IsEncryptedMedia(info) ? null : new GalleryImage(address, default);
        if (Sha1(info) == null && string.IsNullOrEmpty(Field(info.GetProperty("encryptInfo"), "encryptedSha1")))
            return null;
        // 缩略图仅在实际展示时领取密钥。缺少封面权限时仍能进入普通相册。
        return new GalleryImage(address, info.Clone());
    }

    public Task<byte[]?> GetThumbnailAsync(CloudServiceItem item, bool large, CancellationToken cancellationToken) =>
        ExecuteAsync<byte[]?>(async token =>
        {
            var source = CurrentGallerySource(item);
            if (source == null) return null;
            var image = large ? source.Preview ?? source.Thumbnail : source.Thumbnail;
            if (image == null) return null;
            var entry = image.ProtectedEntry;
            using var record = entry.ValueKind == JsonValueKind.Object ? OpenRecord(source.Service, entry) : null;
            var limit = large ? 8 * 1024 * 1024 : 2 * 1024 * 1024;
            var bytes = await ReadMediaStorageAsync(image.Address, limit, token).ConfigureAwait(false);
            if (record == null) return bytes;

            token.ThrowIfCancellationRequested();
            if (Field(entry, "size") is { } size && Number(size) != bytes.Length ||
                record.EncryptedSha1 is { } encryptedHash && !MatchesMediaHash(bytes, encryptedHash))
                throw new CloudContentIntegrityException();
            var clear = record.DecryptFile(bytes);
            if (!IsGalleryImage(clear) || Sha1(entry) is { } hash && !MatchesMediaHash(clear, hash))
            {
                CryptographicOperations.ZeroMemory(clear);
                throw new CloudContentIntegrityException();
            }
            return clear;
        }, cancellationToken);

    private static bool IsGalleryImage(ReadOnlySpan<byte> bytes) =>
        bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] or [0xff, 0xd8, 0xff, .., 0xff, 0xd9] ||
        bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ||
        bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8);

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
            var kind = item.IsVideo ? "video" : "image";
            var id = CheckedId(item.Id);
            var blocksPath = FormattableString.Invariant($"/gallery/{kind}/storage?id={id}&ts={now}");
            var path = item.IsProtected
                ? blocksPath
                : FormattableString.Invariant($"/gallery/storage?ts={now}&id={id}&callBack=download");
            var data = await ReadServiceDataAsync(path, token, allowRecordEnvelope: true).ConfigureAwait(false);
            VerifyGalleryStorage(data, item, source, allowRecordEnvelope: true);
            var needsBlocks = item.IsProtected || HasRecordEnvelope(data) || IsEncryptedMedia(data);
            if (needsBlocks && !item.IsProtected && !data.TryGetProperty("kss", out _))
            {
                // 普通条目也可能在详情中首次要求验证，此时重新获取分块清单。
                data = await ReadServiceDataAsync(blocksPath, token, allowRecordEnvelope: true).ConfigureAwait(false);
                VerifyGalleryStorage(data, item, source, allowRecordEnvelope: true);
            }
            if (HasRecordEnvelope(data))
                return await DownloadProtectedMediaAsync(CloudService.Gallery, data, item, destination, token)
                    .ConfigureAwait(false);
            if (needsBlocks) throw new CloudEncryptionException(isUnconfirmed: true);
            var bytes = await ReadMediaStorageAsync(Required(data, "url"), 64 * 1024, token).ConfigureAwait(false);
            var payload = ParseGalleryCallback(bytes);
            VerifyGalleryStorage(payload, item, source);
            var uri = MediaStorageUri(Property(payload, "url", JsonValueKind.String).GetString()!);
            var meta = Property(payload, "meta", JsonValueKind.String).GetString();
            if (string.IsNullOrWhiteSpace(meta) || meta.Any(char.IsControl)) throw InvalidResponse();
            return await DownloadContentAsync(uri, size, hash, destination, token, meta).ConfigureAwait(false);
        }, cancellationToken);
    }

    private void VerifyGalleryStorage(JsonElement data, CloudServiceItem item, GallerySource source,
        bool allowRecordEnvelope = false)
    {
        var code = Field(data, "code");
        if (IsRestrictedGalleryEntry(data, allowRecordEnvelope) || code is "401" or "403")
            throw new CloudItemAccessException();
        if (IsRemovedGalleryEntry(data) || code is not (null or "0") ||
            Field(data, "id") is { } id && id != item.Id ||
            Field(data, "type") is { } type && type != (item.IsVideo ? "video" : "image") ||
            Field(data, "size") is { } size && Number(size) != item.Size ||
            Sha1(data) is { } hash && !hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
        GalleryAlbumId(data, source.AlbumId);
        if (data.TryGetProperty("kss", out var kss))
        {
            if (kss.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            if (IsRemovedGalleryEntry(kss) || IsRestrictedGalleryEntry(kss))
                throw new CloudItemAccessException();
            GalleryAlbumId(kss, source.AlbumId);
        }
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
