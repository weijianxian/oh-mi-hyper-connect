// 独立实现。附件登记与正文引用字段参考 micloud-cli 8f7f043 的 note/types.ts 和 note/converter.ts。
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudNoteImages
{
    private const int MaxNoteImageBytes = 16 * 1024 * 1024;
    private const int MaxNoteImages = 128;
    private readonly ConditionalWeakTable<CloudServiceItem, NoteImageOwner> _noteImageOwners = new();
    private readonly ConditionalWeakTable<CloudNoteImage, NoteImageSource> _noteImageSources = new();

    private sealed record NoteImageOwner(WeakReference<XiaomiDriveSession> Session, string? Tag,
        Dictionary<string, NoteImageFile?>? Files)
    {
        public override string ToString() => nameof(NoteImageOwner);
    }

    private sealed record NoteImageFile(string Id, string Mime, string Sha1, int? Size)
    {
        public override string ToString() => nameof(NoteImageFile);
    }

    private sealed record NoteImageVersion(CloudServiceItem Item, string? Tag, string ContentHash, string? Title = null)
    {
        public override string ToString() => nameof(NoteImageVersion);
    }

    private sealed record NoteImageSource(NoteImageVersion Version, NoteImageFile File)
    {
        public override string ToString() => nameof(NoteImageSource);
    }

    // 必须是当前登录下普通笔记列表的原对象。弱引用避免旧页面延长票据寿命。
    private NoteImageOwner? CurrentNoteImageOwner(CloudServiceItem item, XiaomiDriveSession session) =>
        _noteImageOwners.TryGetValue(item, out var owner) && owner.Session.TryGetTarget(out var original) &&
        ReferenceEquals(original, session) ? owner : null;

    public Task<CloudNoteDocument> ReadNoteWithImagesAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var (entry, extra, content, _, _) = await ReadNoteDetailAsync(item, token).ConfigureAwait(false);
            var session = _session ?? throw new CloudLoginRequiredException();
            var files = VisibleNoteImages(CurrentNoteImageOwner(item, session), entry, extra, content, token, out var tag);
            if (files is not { Count: > 0 }) return new CloudNoteDocument(NoteText(entry, content, token), []);

            var formatter = new NoteFormatter();
            var (text, positions) = formatter.FormatNoteImages(entry, content, files, token);
            if (positions.Count == 0 || !ReferenceEquals(session, _session)) return new CloudNoteDocument(text, []);
            var version = new NoteImageVersion(item, tag, NoteImageContentHash(content));
            var images = new List<CloudNoteImage>(positions.Count);
            foreach (var (offset, file) in positions)
            {
                token.ThrowIfCancellationRequested();
                var image = new CloudNoteImage(offset);
                _noteImageSources.Add(image, new NoteImageSource(version, file));
                images.Add(image);
            }
            return new CloudNoteDocument(text, images.AsReadOnly());
        }, cancellationToken);

    public Task<byte[]> ReadNoteImageAsync(CloudServiceItem item, CloudNoteImage image,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        if (CurrentNoteImageOwner(item, session) is not { } owner ||
            !_noteImageSources.TryGetValue(image, out var source) || !ReferenceEquals(source.Version.Item, item) ||
            !await MatchesNoteImagesAsync(session, owner, source.Version, [source.File], token).ConfigureAwait(false))
            throw NoteImageChanged();

        token.ThrowIfCancellationRequested();
        return await DownloadNoteImageAsync(session, source.File, token).ConfigureAwait(false);
    }, cancellationToken);

    private Dictionary<string, NoteImageFile?>? VisibleNoteImages(NoteImageOwner? owner, JsonElement entry,
        JsonElement extra, string content, CancellationToken token, out string? tag)
    {
        tag = null;
        if (owner == null || !content.AsSpan().ContainsAny('<', '☺') || !AllowsNoteImages(entry, extra) ||
            !TryNoteImageTag(entry, out tag) || owner.Tag != null && owner.Tag != tag) return null;
        return NoteImageFiles(entry, token, owner.Files);
    }

    private async Task<bool> MatchesNoteImagesAsync(XiaomiDriveSession session, NoteImageOwner owner,
        NoteImageVersion version, IReadOnlyList<NoteImageFile> expected, CancellationToken token)
    {
        // 先重读同一篇笔记。纯文本中不同的附件都会显示为 [图片]，因此比较排版前的正文。
        try
        {
            var (entry, extra, content, title, _) = await ReadNoteDetailAsync(version.Item, token).ConfigureAwait(false);
            if (!AllowsNoteImages(entry, extra)) throw new CloudEncryptionException(isUnconfirmed: true);
            if (!ReferenceEquals(session, _session) || !TryNoteImageTag(entry, out var tag) || tag != version.Tag ||
                version.Title != null && title != version.Title || NoteImageContentHash(content) != version.ContentHash)
                return false;
            var files = NoteImageFiles(entry, token, owner.Files);
            return files != null && expected.All(file => files.GetValueOrDefault(file.Id) == file);
        }
        catch (InvalidDataException)
        {
            // 详情已删除、归属不符或无法确认时，一并撤下旧的正文和摘要。
            throw new CloudEncryptionException(isUnconfirmed: true);
        }
    }

    private static string NoteImageContentHash(string content) =>
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(content.AsSpan())));

    private static CloudNoteImageException NoteImageChanged() => new("笔记或图片已变更，请刷新笔记后重试。");

    private static bool TryNoteImageTag(JsonElement entry, out string? tag)
    {
        tag = null;
        try
        {
            if (Field(entry, "tag") is { } version) tag = CheckedNoteTag(version);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    // 正文验证成功也不能据此推断图片的授权。列表、详情和附件各自检查，任一层无法确认就隐藏入口。
    private static bool AllowsNoteImages(JsonElement entry, JsonElement extra)
    {
        try
        {
            return !HasRecordEnvelope(entry) && PlainImageData(entry) &&
                (extra.ValueKind != JsonValueKind.Object || PlainImageData(extra)) &&
                (!entry.TryGetProperty("setting", out var setting) || setting.ValueKind == JsonValueKind.Null ||
                 PlainImageData(setting));
        }
        catch (Exception error) when (error is InvalidDataException or CloudEncryptionException)
        {
            return false;
        }
    }

    // 列表可省略附件清单。显式空清单、格式异常和受限记录均不能从详情恢复。
    private Dictionary<string, NoteImageFile?>? NoteImageFiles(JsonElement entry, CancellationToken token,
        Dictionary<string, NoteImageFile?>? listed = null)
    {
        entry.TryGetProperty("files", out var legacy);
        JsonElement registered = default;
        if (entry.TryGetProperty("setting", out var setting) && setting.ValueKind == JsonValueKind.Object)
            setting.TryGetProperty("data", out registered);
        var hasRegistration = registered.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        var hasLegacy = legacy.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        if (!hasRegistration && !hasLegacy) return null;

        var files = new Dictionary<string, NoteImageFile?>(StringComparer.Ordinal);
        try
        {
            if (hasRegistration) Collect(registered, onlyCheckConflicts: false);
            if (hasLegacy) Collect(legacy, onlyCheckConflicts: hasRegistration);
        }
        catch (Exception error) when (error is InvalidDataException or CloudEncryptionException)
        {
            // 无法确认清单归属时仍按原规则阅读文字。
            files.Clear();
        }
        return files;

        void Collect(JsonElement rows, bool onlyCheckConflicts)
        {
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 1024) throw InvalidResponse();
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                var raw = ImageId(row, "rawId");
                var fileId = ImageId(row, "fileId");
                if (raw != null && fileId != null && raw != fileId)
                {
                    files[raw] = files[fileId] = null;
                    continue;
                }
                var id = raw ?? fileId;
                if (id == null)
                {
                    // 旧清单可能只用 digest 作为标识，此时没有独立的文件编号可核对。
                    if (Field(row, "digest") is { Length: > 0 and <= 512 } alias) files[alias] = null;
                    continue;
                }
                if (onlyCheckConflicts && !files.ContainsKey(id)) continue;
                var file = NoteImageMetadata(row, id);
                if (listed != null && file != null)
                {
                    var expected = listed.GetValueOrDefault(id);
                    if (expected == null || expected.Mime != file.Mime || expected.Sha1 != file.Sha1 ||
                        expected.Size != null && file.Size != null && expected.Size != file.Size)
                        file = null;
                    else if (expected.Size != null) file = expected;
                }
                if (!files.TryAdd(id, file) && files[id] != file) files[id] = null;
            }
        }

        static string? ImageId(JsonElement row, string field)
        {
            if (!row.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String) throw InvalidResponse();
            var id = value.GetString()!;
            if (id.Length == 0) return null;
            if (id.Length > 512 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                throw InvalidResponse();
            return id;
        }
    }

    private static bool PlainImageData(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && (Field(data, "status")?.ToLowerInvariant() is null or "normal" or "0") &&
        (Field(data, "showStatus")?.ToLowerInvariant() is null or "normal") &&
        !IsEncryptedMedia(data) && !PrivateFlag(data, "isDeleted") && !PrivateFlag(data, "deleted") &&
        !PrivateFlag(data, "hideType") && !PrivateFlag(data, "encrypted") &&
        !PrivateFlag(data, "isEncrypted") && !data.TryGetProperty("kss", out _) &&
        (!data.TryGetProperty("storage", out var storage) || storage.ValueKind == JsonValueKind.Null);

    private NoteImageFile? NoteImageMetadata(JsonElement row, string id)
    {
        try
        {
            if (!CheckNoteAccess(row, out var extra, out var folder, skipRestricted: true, allowRecordEnvelope: false) ||
                folder != null || !AllowsNoteImages(row, extra)) return null;
            var mime = Field(row, "mimeType")?.ToLowerInvariant();
            if (mime is not ("image/png" or "image/jpeg" or "image/gif")) return null;
            // digest 也可能是旧附件的标识。只有与实际文件 SHA-1 逐字节相符的摘要才可使用。
            var digest = Field(row, "digest");
            var hash = Sha1(row) ?? digest;
            if (hash is not { Length: 40 } || !hash.All(char.IsAsciiHexDigit) ||
                digest != null && !hash.Equals(digest, StringComparison.OrdinalIgnoreCase)) return null;
            int? size = null;
            if (Field(row, "size") is { } length)
            {
                var bytes = Number(length);
                if (bytes is <= 0 or > MaxNoteImageBytes) return null;
                size = (int)bytes;
            }
            return new NoteImageFile(id, mime, hash.ToUpperInvariant(), size);
        }
        catch (Exception error) when (error is InvalidDataException or CloudEncryptionException)
        {
            return null;
        }
    }

    private sealed partial class NoteFormatter
    {
        private Dictionary<string, NoteImageFile?>? _imageFiles;
        private List<(int Offset, NoteImageFile File)>? _imagePositions;

        public (string Text, List<(int Offset, NoteImageFile File)> Positions) FormatNoteImages(
            JsonElement entry, string content, Dictionary<string, NoteImageFile?> files, CancellationToken token)
        {
            _imageFiles = files;
            _imagePositions = [];
            var formatted = Format(entry, content, token);
            var text = WebUtility.HtmlDecode(formatted);
            // 实体可能缩短前文，按相邻标记之间的文字分段换算，避免反复解码整篇前缀。
            int start = 0, removed = 0;
            for (var i = 0; i < _imagePositions.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var (offset, file) = _imagePositions[i];
                if (text.Length != formatted.Length)
                {
                    var before = formatted[start..offset];
                    removed += before.Length - WebUtility.HtmlDecode(before).Length;
                }
                start = offset + CloudNoteImage.Marker.Length;
                var position = offset - removed;
                if (position < 0 || position > text.Length - CloudNoteImage.Marker.Length ||
                    !text.AsSpan(position).StartsWith(CloudNoteImage.Marker, StringComparison.Ordinal))
                    return (text, []);
                _imagePositions[i] = (position, file);
            }
            return (text, _imagePositions);
        }

        // 只记录原排版器实际生成的标记，正文里的字面 [图片] 和转义标签始终是普通文字。
        private void WriteImage(ReadOnlySpan<char> tag, string? id = null)
        {
            var offset = Append(CloudNoteImage.Marker);
            if (_imagePositions == null) return;
            _imageReferences++;
            if (_imageFiles == null || _imagePositions.Count >= MaxNoteImages) return;
            id ??= ImageTagId(tag);
            if (id != null && _imageFiles.TryGetValue(id, out var file) && file != null)
                _imagePositions.Add((offset, file));
        }

        private static string? ImageTagId(ReadOnlySpan<char> tag)
        {
            if (!tag.StartsWith("<img", StringComparison.Ordinal) || !tag.EndsWith("/>", StringComparison.Ordinal))
                return null;
            string? id = null;
            bool hasDisplay = false, hasDescription = false;
            var attributes = tag[4..^2];
            var end = 0;
            foreach (var match in Attribute.EnumerateMatches(attributes))
            {
                if (match.Index != end) return null;
                var pair = attributes.Slice(match.Index, match.Length);
                var split = pair.IndexOf('=');
                var name = pair[..split].Trim();
                var value = pair[(split + 1)..].Trim()[1..^1];
                if (name.SequenceEqual("fileid") && id == null && value.Length is > 0 and <= 512)
                    id = value.ToString();
                else if (name.SequenceEqual("imgshow") && !hasDisplay && value.SequenceEqual("0"))
                    hasDisplay = true;
                else if (name.SequenceEqual("imgdes") && !hasDescription)
                    hasDescription = true;
                else return null;
                end = match.Index + match.Length;
            }
            return attributes[end..].Trim().IsEmpty ? id : null;
        }
    }
}
