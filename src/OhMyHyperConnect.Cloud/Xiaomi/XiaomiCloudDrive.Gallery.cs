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
    private const int GalleryPreviewLimit = 8 * 1024 * 1024;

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

    // 仅用于相册分页和展示。缺省值只适用于字段缺失，显式 null 或异常值交由调用方处理。
    private static bool? GalleryFlag(JsonElement entry, string name, bool? whenMissing = null)
    {
        if (!entry.TryGetProperty(name, out var flag)) return whenMissing;
        return flag.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => flag.GetBoolean(),
            JsonValueKind.Number => flag.GetRawText() switch { "1" => true, "0" => false, _ => null },
            JsonValueKind.String when flag.ValueEquals("true") || flag.ValueEquals("1") => true,
            JsonValueKind.String when flag.ValueEquals("false") || flag.ValueEquals("0") => false,
            _ => null
        };
    }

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

    private enum GalleryAccess { Plain, MediaFlag, NeedsDetails, Record, Restricted, Unsupported }

    private bool IsRestrictedGalleryEntry(JsonElement entry) => GalleryAccessOf(entry) != GalleryAccess.Plain;

    private GalleryAccess GalleryAccessOf(JsonElement entry)
    {
        if (!CheckServiceVisibility(entry, skipRestricted: true) || InPrivateAlbum(entry))
            return GalleryAccess.Restricted;
        if (entry.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.Object &&
            (InPrivateAlbum(storage) || IsRemovedGalleryEntry(storage) || IsEncryptedMedia(storage)))
            return GalleryAccess.Restricted;

        var enabled = IsProtectionEnabled(entry, false);
        var media = IsEncryptedMedia(entry);
        var hasInfo = HasProtectionInfo(entry, false);
        if (!enabled && !hasInfo) return media ? GalleryAccess.MediaFlag : GalleryAccess.Plain;
        entry.TryGetProperty("encryptInfo", out var info);
        if (info.ValueKind == JsonValueKind.Object)
        {
            if (SupportsGalleryRecord(info)) return GalleryAccess.Record;
            // 空对象只有在同时明确标记了加密媒体时才表示详情待取。残缺的信封不能降级成标记。
            if (!media || info.EnumerateObject().Any()) return GalleryAccess.Unsupported;
        }
        if (info.ValueKind == JsonValueKind.False || !media && entry.TryGetProperty("isEncryptMedia", out _) ||
            !enabled && entry.TryGetProperty("e2eeStatus", out _))
            return GalleryAccess.Unsupported;
        // encryptInfo=true 或 e2eeStatus=open 仅能用于核对原件，不能授权读取预览或普通下载地址。
        return GalleryAccess.NeedsDetails;
    }

    private static bool SupportsGalleryRecord(JsonElement info) =>
        XiaomiCloudRecord.SupportsMedia(info) &&
        (!info.TryGetProperty("encryptedSha1", out var hash) || hash.ValueKind == JsonValueKind.Null ||
            hash.ValueKind == JsonValueKind.String && (hash.ValueEquals("") ||
                hash.GetString() is { Length: 40 } value && value.All(char.IsAsciiHexDigit)));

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
            var more = !(GalleryFlag(data, "isLastPage") ?? throw InvalidResponse());
            if (!data.TryGetProperty(albums ? "albums" : "galleries", out var rows))
                return more ? throw IncompleteList() : new CloudServicePage([]);
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > GalleryPageSize ||
                more && (rows.GetArrayLength() == 0 || index == int.MaxValue))
                throw IncompleteList();

            var nextPage = more ? (index + 1).ToString(CultureInfo.InvariantCulture) : null;
            return ParseGalleryRows(rows, albums, albumId, nextPage, token);
        }, cancellationToken);

    // 智能搜索和普通相册共用权限判断、解密及原始条目的下载授权。
    private CloudServicePage ParseGalleryRows(JsonElement rows, bool albums, string? albumId, string? nextPage,
        CancellationToken token)
    {
        var userId = _session?.UserId ?? throw new CloudLoginRequiredException();
        var items = new List<CloudServiceItem>(rows.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var protectedCount = 0;
        var unsupportedCount = 0;
        var invalidCount = 0;
        var lockedItems = false;
        var lockedPreviews = false;
        var hasIntegrityFailure = false;
        var service = albums ? CloudService.Albums : CloudService.Gallery;
        foreach (var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            if (IsRemovedGalleryEntry(row)) continue;
            var access = GalleryAccessOf(row);
            if (access == GalleryAccess.Restricted || albums && IsPrivateAlbum(Field(row, "id")))
            {
                protectedCount++;
                continue;
            }
            if (access == GalleryAccess.Unsupported || albums && access == GalleryAccess.NeedsDetails)
            {
                protectedCount++;
                unsupportedCount++;
                continue;
            }
            var group = albums ? null : GalleryAlbumId(row, albumId == "videos" ? null : albumId);
            var isProtected = access != GalleryAccess.Plain;
            CloudServiceItem item;
            try
            {
                item = ParseGalleryItem(row, albums) with { IsProtected = isProtected };
                if (access == GalleryAccess.NeedsDetails && (item.Id == "0" || item.Size is null or <= 0 || item.Sha1 == null))
                    throw InvalidResponse();
            }
            catch (InvalidDataException) when (access == GalleryAccess.NeedsDetails)
            {
                protectedCount++;
                unsupportedCount++;
                continue;
            }
            catch (InvalidDataException) when (isProtected)
            {
                // 损坏的受保护条目无法用于预览或下载，也不应为它单独请求验证码。
                invalidCount++;
                continue;
            }
            if (item.Id == "0" || !ids.Add(item.Id)) throw InvalidResponse();
            try
            {
                using var record = access == GalleryAccess.Record ? OpenRecord(service, row) : null;
                var thumbnail = albums ? AlbumCover(row, item.Id, isProtected) :
                    GalleryThumbnail(row, "thumbnailInfo", item.Id, group, isProtected);
                var preview = albums ? null :
                    GalleryThumbnail(row, "bigThumbnailInfo", item.Id, group, isProtected);
                // 原件元数据可读时，封面或大图仍可能需要单独的版本。保留条目，不重复计数。
                lockedPreviews |= NeedsGalleryKey(thumbnail) || NeedsGalleryKey(preview);
                _gallerySources.Add(item, new GallerySource(userId, _lifetime.Token, service, group,
                    thumbnail, preview));
                items.Add(item);
            }
            catch (CloudVerificationRequiredException)
            {
                protectedCount++;
                lockedItems = true;
            }
            catch (CloudContentIntegrityException)
            {
                protectedCount++;
                hasIntegrityFailure = true;
            }
        }
        return new CloudServicePage(items, nextPage, protectedCount)
        {
            InvalidCount = invalidCount,
            UnsupportedGalleryCount = unsupportedCount,
            HasLockedGalleryItems = lockedItems,
            RequiresVerification = lockedItems || lockedPreviews,
            HasIntegrityFailure = hasIntegrityFailure
        };
    }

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
        return new CloudServiceItem(id, name, modified, Number(Required(row, "size")), Sha1(row)?.ToLowerInvariant(),
            IsVideo: type == "video") { TakenAt = GalleryTakenAt(row) };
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
        try
        {
            if (IsRemovedGalleryEntry(info)) return null;
            var access = GalleryAccessOf(info);
            if (access is not (GalleryAccess.Plain or GalleryAccess.Record) ||
                GalleryFlag(info, "isUrl", whenMissing: true) != true ||
                Field(info, addressField) is not { Length: > 0 } address ||
                mediaId != null && Field(info, "id") is { } id && id != mediaId)
                return null;
            GalleryAlbumId(info, albumId);

            // 封面、小图和大图各自授权。原件信封不能证明缩略图的来源或解密参数。
            if (access == GalleryAccess.Plain)
                return isProtected ? null : new GalleryImage(address, default);
            _ = MediaStorageUri(address);
            if (Field(info, "size") is { } size && Number(size) is 0 or > GalleryPreviewLimit ||
                Sha1(info) == null && string.IsNullOrEmpty(Field(info.GetProperty("encryptInfo"), "encryptedSha1")))
                return null;
            // 缩略图仅在实际展示时领取密钥。缺少封面权限时仍能进入普通相册。
            return new GalleryImage(address, info.Clone());
        }
        catch (Exception error) when (error is InvalidDataException or CloudEncryptionException)
        {
            // 单独拒绝归属、保护状态或元数据异常的预览，原件仍有独立的权限检查。
            return null;
        }
    }

    private bool NeedsGalleryKey(GalleryImage? image)
    {
        if (image?.ProtectedEntry.ValueKind != JsonValueKind.Object ||
            !XiaomiCloudKeyExchange.TryVersion(image.ProtectedEntry.GetProperty("encryptInfo"), out var version))
            return false;
        lock (_state) return CurrentGrant(CloudService.Gallery)?.Keys.ContainsKey(version) != true;
    }

    public bool RequiresGalleryPreviewVerification(CloudServiceItem item)
    {
        lock (_state)
        {
            return !_disposed && _session != null && CurrentGallerySource(item) is { } source &&
                (NeedsGalleryKey(source.Thumbnail) || NeedsGalleryKey(source.Preview));
        }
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
            var limit = large ? GalleryPreviewLimit : 2 * 1024 * 1024;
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
        return ExecuteAsync(token => ReadGalleryOriginalAsync(item, destination, token), cancellationToken);
    }

    private GalleryAccess VerifyGalleryStorage(JsonElement data, CloudServiceItem item, GallerySource source,
        bool allowRecordEnvelope = false)
    {
        var code = Field(data, "code");
        var access = GalleryAccessOf(data);
        if (access == GalleryAccess.Restricted || !allowRecordEnvelope && access != GalleryAccess.Plain ||
            code is "401" or "403")
            throw new CloudItemAccessException();
        if (access == GalleryAccess.Unsupported) throw new CloudEncryptionException();
        if (IsRemovedGalleryEntry(data) || code is not (null or "0") ||
            Field(data, "id") is { } id && id != item.Id ||
            Field(data, "type") is { } type && type != (item.IsVideo ? "video" : "image") ||
            Field(data, "size") is { } size && Number(size) != item.Size ||
            Sha1(data) is { } hash && !hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
        GalleryAlbumId(data, source.AlbumId);
        if (!data.TryGetProperty("kss", out var kss)) return access;
        if (kss.ValueKind == JsonValueKind.Null && access != GalleryAccess.Plain) return access;
        if (kss.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        if (IsRemovedGalleryEntry(kss) || IsRestrictedGalleryEntry(kss))
            throw new CloudItemAccessException();
        GalleryAlbumId(kss, source.AlbumId);
        return access;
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
