// 独立实现。只读分页参考 xiaomi-drive-go 0dac45c 的 trash.go 和 micloud-cli 8f7f043 的 recording/client.ts。
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudTrash
{
    private const string RecordingTrashPath = RecorderPath + "/deleted";
    private const int TrashPageLimit = 500;

    private sealed record TrashCursor(string Value, ImmutableHashSet<string> Tokens, ImmutableHashSet<string> Ids);
    private sealed record TrashEntry(CloudTrashItem? Item, string? Hash = null, bool Restricted = false,
        string? AlbumId = null);

    // 游标只随本次凭据和原始页对象存活。翻页时仅继承去重集合，不保留旧页名称或响应。
    private readonly ConditionalWeakTable<XiaomiDriveSession, ConditionalWeakTable<CloudTrashPage, TrashCursor>>
        _trashCursors = new();

    public Task<CloudTrashPage> ListTrashAsync(CloudTrashSource source, CloudTrashPage? previous,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var session = _session ?? throw new CloudLoginRequiredException();
            var cursor = TrashPageCursor(session, source, previous);
            var gallery = source == CloudTrashSource.Gallery;
            var value = Uri.EscapeDataString(cursor.Value);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = source switch
            {
                CloudTrashSource.Drive => FormattableString.Invariant($"/drive/user/trash?cursor={value}&ts={now}"),
                CloudTrashSource.Recordings => FormattableString.Invariant(
                    $"{RecordingTrashPath}?syncToken={value}&limit={TrashPageLimit}&ts={now}"),
                CloudTrashSource.Gallery => FormattableString.Invariant(
                    $"{GalleryTrashPath}?_dc={now}&maxTag=0&limit={ICloudTrash.GalleryBatchLimit}"),
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            if (!gallery && TrashAccessDenied(data)) throw new CloudItemAccessException();
            var truncated = gallery && GalleryTrashTruncated(data);
            data.TryGetProperty(gallery ? "content" : "list", out var rows);
            if (source == CloudTrashSource.Recordings && rows.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                rows = JsonElement.Parse("[]"u8);
            var limit = gallery ? ICloudTrash.GalleryBatchLimit : TrashPageLimit;
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > limit)
                throw InvalidResponse();

            var entries = new Dictionary<string, TrashEntry>(StringComparer.Ordinal);
            var invalid = 0;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                string id;
                try
                {
                    if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    id = CheckedId(Required(row, "id"));
                    if (id == "0") throw InvalidResponse();
                }
                catch (InvalidDataException)
                {
                    invalid++;
                    continue;
                }
                if (cursor.Ids.Contains(id)) continue;
                var entry = ReadTrashEntry(source, row);
                if (entries.TryGetValue(id, out var first))
                {
                    // 受限副本优先，展示字段或摘要冲突时撤下整组。
                    if (first.Restricted || first == entry) continue;
                    if (!entry.Restricted) entry = new TrashEntry(null);
                }
                entries[id] = entry;
            }

            var number = (previous?.Number ?? 0) + 1;
            var next = gallery ? null : NextTrashCursor(source, data);
            if (next != null)
                truncated = number >= 1000 || cursor.Ids.Count + entries.Count >= 50_000 ||
                    cursor.Tokens.Contains(next) || source == CloudTrashSource.Drive && rows.GetArrayLength() == 0;
            var items = entries.Values.Select(entry => entry.Item).OfType<CloudTrashItem>().ToArray();
            var restricted = entries.Values.Count(entry => entry.Restricted);
            invalid += entries.Count - restricted - items.Length;
            var page = new CloudTrashPage(source, number, Array.AsReadOnly(items), restricted, invalid,
                next != null && !truncated, truncated);

            token.ThrowIfCancellationRequested();
            var current = _session ?? throw new CloudLoginRequiredException();
            if (current.UserId != session.UserId) throw new CloudItemAccessException();
            if (next != null && !truncated)
            {
                var continuation = new TrashCursor(next, cursor.Tokens.Add(next), cursor.Ids.Union(entries.Keys));
                _trashCursors.GetOrCreateValue(current).Add(page, continuation);
            }
            return page;
        }, cancellationToken);

    private TrashCursor TrashPageCursor(XiaomiDriveSession session, CloudTrashSource source, CloudTrashPage? previous)
    {
        if (previous == null)
            return new TrashCursor("", ImmutableHashSet<string>.Empty, ImmutableHashSet<string>.Empty);
        if (source == CloudTrashSource.Gallery || previous.Source != source ||
            !_trashCursors.TryGetValue(session, out var pages) || !pages.TryGetValue(previous, out var cursor))
            throw new CloudItemAccessException();
        return cursor;
    }

    private static string? NextTrashCursor(CloudTrashSource source, JsonElement data)
    {
        // 云盘末页也可能带 cursor，录音则只根据 syncToken 判断后续页。
        if (source == CloudTrashSource.Drive && !HasMore(data, 0, null)) return null;
        var field = source == CloudTrashSource.Drive ? "cursor" : "syncToken";
        data.TryGetProperty(field, out var value);
        if (source == CloudTrashSource.Recordings && value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String) throw IncompleteList();
        var next = value.GetString();
        if (source == CloudTrashSource.Recordings && next == "") return null;
        if (string.IsNullOrWhiteSpace(next) || next.Length > 4096 || next.Any(char.IsControl)) throw IncompleteList();
        return next;
    }

    private TrashEntry ReadTrashEntry(CloudTrashSource source, JsonElement row)
    {
        try
        {
            var gallery = source == CloudTrashSource.Gallery;
            if (!CanReadTrashEntry(row, gallery)) return new TrashEntry(null, Restricted: true);
            var name = Property(row, gallery ? "fileName" : "name", JsonValueKind.String).GetString();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || name.Any(char.IsControl) ||
                name.IndexOfAny(['/', '\\']) >= 0) throw InvalidResponse();
            var size = Number(Required(row, "size"));
            var hash = Sha1(row)?.ToLowerInvariant();
            if (gallery) return ReadGalleryTrashEntry(row, name, size, hash);
            var type = Field(row, "type")?.ToLowerInvariant();
            if (source == CloudTrashSource.Recordings)
            {
                if (type is not (null or "file") || Field(row, "parent_id") is not (null or "0"))
                    throw InvalidResponse();
                var deleted = Field(row, "modify_time") == "" ? null : ServiceTime(row, "modify_time");
                var (fileName, recording) = RecordingName(row, size, modified: null);
                return new TrashEntry(new CloudTrashItem(fileName, size, DeletedAt: deleted,
                    RecordingDescription: RecordingDescription(recording)), hash);
            }

            if (type is not (null or "" or "doc" or "pic" or "video" or "audio" or "other" or "file"))
                throw InvalidResponse();
            return new TrashEntry(new CloudTrashItem(name, size, ModifiedAt: ServiceTime(row, "modifyTime")), hash);
        }
        catch (CloudEncryptionException error) when (!error.IsRoot)
        {
            return new TrashEntry(null, Restricted: true);
        }
        catch (InvalidDataException)
        {
            return new TrashEntry(null);
        }
    }

    private static bool TrashAccessDenied(JsonElement entry) =>
        Field(entry, "status")?.ToLowerInvariant() is not (null or "normal" or "deleted") ||
        Field(entry, "showStatus")?.ToLowerInvariant() is not (null or "normal") ||
        Field(entry, "code") is not (null or "0") || Field(entry, "errCode") is not (null or "0");

    private bool CanReadTrashEntry(JsonElement row, bool gallery)
    {
        // 仅回收站的顶层条目允许 deleted。附属信息继续按普通云服务权限检查。
        VerifyServiceOwner(row);
        if (IsPrivateServiceEntry(row) || IsProtected(row) || TrashAccessDenied(row)) return false;
        if (gallery && !PlainGalleryTrashMetadata(row)) return false;
        if (!CanReadField("storage") || !CanReadField("kss")) return false;
        if (gallery && (!CanReadField("thumbnailInfo") || !CanReadField("bigThumbnailInfo"))) return false;
        if (!row.TryGetProperty("extraInfo", out var extra) || extra.ValueKind == JsonValueKind.Null) return true;
        if (extra.ValueKind == JsonValueKind.String)
        {
            var text = extra.GetString();
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (text.Length > 4096) return false;
            try
            {
                extra = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            }
            catch (JsonException) { return false; }
        }
        return CanReadMetadata(extra);

        bool CanReadField(string field) =>
            !row.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null || CanReadMetadata(value);

        bool CanReadMetadata(JsonElement metadata)
        {
            if (!CheckServiceAccess(metadata, skipRestricted: true) || TrashAccessDenied(metadata)) return false;
            if (!gallery) return true;
            return !IsRemovedGalleryEntry(metadata) && PlainGalleryTrashMetadata(metadata, GalleryAlbumId(row, null));
        }
    }
}
