// 独立实现。录音接口字段和分页约定参考 micloud-cli 8f7f043（AGPL-3.0-only）docs/recording-api.md。
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string RecorderPath = "/sfs/ns/recorder";
    private const string RecordingListPath = RecorderPath + "/dir/0/list";
    private const int RecordingPageSize = 50;

    public Task<CloudServicePage> ListRecordingsAsync(string? page, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var offset = Number(page ?? "0");
            if (offset > long.MaxValue - RecordingPageSize) throw InvalidResponse();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant(
                $"{RecordingListPath}?offset={offset}&limit={RecordingPageSize}&_dc={now}&ts={now}");
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            if (!data.TryGetProperty("list", out var rows) || rows.ValueKind == JsonValueKind.Null)
                return new CloudServicePage([]);
            if (rows.ValueKind != JsonValueKind.Array) throw InvalidResponse();
            var count = rows.GetArrayLength();
            if (count > RecordingPageSize) throw InvalidResponse();
            var items = new List<CloudServiceItem>(count);
            var itemIndices = new Dictionary<string, int>(StringComparer.Ordinal);
            var restrictedIds = new HashSet<string>(StringComparer.Ordinal);
            var removedIds = new HashSet<string>(StringComparer.Ordinal);
            var verificationIds = new HashSet<string>(StringComparer.Ordinal);
            var hasIntegrityFailure = false;
            var restrictedWithoutId = 0;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                var removed = IsRemoved(row);
                if (removed || !CheckServiceAccess(row, skipRestricted: true, allowRecordEnvelope: true))
                {
                    ValidateRecordingFlags(row);
                    if (row.TryGetProperty("storage", out var storage) && storage.ValueKind != JsonValueKind.Null)
                        ValidateRecordingFlags(storage);
                    if (Field(row, "id") is { Length: > 0 } excludedId)
                        (removed ? removedIds : restrictedIds).Add(excludedId);
                    else if (!removed)
                        restrictedWithoutId++;
                    continue;
                }

                var id = CheckedId(Required(row, "id"));
                if (id == "0" || Field(row, "parent_id") is { } parent && parent != "0" ||
                    Field(row, "type") is { } type && !type.Equals("file", StringComparison.OrdinalIgnoreCase))
                    throw InvalidResponse();
                var isProtected = HasRecordEnvelope(row);
                if (isProtected)
                {
                    try
                    {
                        using var record = OpenRecord(CloudService.Recordings, row);
                    }
                    catch (CloudVerificationRequiredException)
                    {
                        verificationIds.Add(id);
                        continue;
                    }
                    catch (CloudContentIntegrityException)
                    {
                        hasIntegrityFailure = true;
                        restrictedIds.Add(id);
                        continue;
                    }
                }
                var size = Number(Required(row, "size"));
                var hash = Sha1(row) ?? throw InvalidResponse();
                var (name, description) = RecordingName(Required(row, "name"), size);
                var modified = Field(row, "modify_time") == ""
                    ? ServiceTime(row, "create_time")
                    : ServiceTime(row, "modify_time", "create_time");
                if (itemIndices.TryAdd(id, items.Count))
                    items.Add(new CloudServiceItem(id, name, modified, size, hash, description)
                        { IsProtected = isProtected });
                else if (isProtected)
                {
                    var index = itemIndices[id];
                    items[index] = items[index] with { IsProtected = true };
                }
            }

            // 同页任一副本被限制或删除即撤下该 ID，偏移量仍按原始行数计算。
            verificationIds.ExceptWith(removedIds);
            verificationIds.ExceptWith(restrictedIds);
            restrictedIds.UnionWith(verificationIds);
            items.RemoveAll(item => restrictedIds.Contains(item.Id) || removedIds.Contains(item.Id));
            var next = count == RecordingPageSize ? (offset + count).ToString(CultureInfo.InvariantCulture) : null;
            return new CloudServicePage(items, next, restrictedIds.Count + restrictedWithoutId)
            {
                RequiresVerification = verificationIds.Count > 0,
                HasIntegrityFailure = hasIntegrityFailure
            };
        }, cancellationToken);

    private static void ValidateRecordingFlags(JsonElement data)
    {
        // 已排除的副本也要逐项核对，避免前一个明确标记掩盖后一个未知状态。
        if (data.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        _ = HasProtectionInfo(data, isRoot: false);
        _ = IsProtectionEnabled(data, isRoot: false);
    }

    public Task DownloadRecordingAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(destination);
        if (item.Id == "0" || item.Size is not long size || size < 0 || !destination.CanWrite)
            throw new ArgumentException("请指定有效的录音和可写入的目标流。");
        return ExecuteAsync(async token =>
        {
            if (item.Sha1 is not { Length: 40 } hash || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("云端录音缺少有效的 SHA-1 校验信息。");

            var path = $"{RecorderPath}/file/{CheckedId(item.Id)}";
            for (var attempt = 0; ; attempt++)
            {
                var blocks = await ReadRecordingBlocksAsync(path, item, token).ConfigureAwait(false);
                if (HasRecordEnvelope(blocks))
                    return await DownloadProtectedMediaAsync(CloudService.Recordings, blocks, item, destination, token)
                        .ConfigureAwait(false);
                if (item.IsProtected) throw new CloudEncryptionException(isUnconfirmed: true);
                var uri = await GetRecordingUrlAsync(path, item, token).ConfigureAwait(false);
                try
                {
                    return await DownloadContentAsync(uri, size, hash, destination, token, isRecording: true)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException error) when (attempt == 0 &&
                    error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone)
                {
                    // 存储节点在写入首字节前拒绝临时地址。重新核对保护状态并只换一次直链。
                    await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                }
            }
        }, cancellationToken);
    }

    private static bool IsValidRecordingRange(HttpContentHeaders headers, long size)
    {
        // 强类型属性会把无法解析的范围视为空。先区分缺失、重复和损坏的响应头。
        if (!headers.NonValidated.TryGetValues("Content-Range", out var values)) return true;
        return values.Count == 1 && size > 0 && headers.ContentRange is { From: 0 } range &&
            range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.To == size - 1 && range.Length == size;
    }

    private static CloudRecordingException RecordingContentError() =>
        new("录音存储节点返回了错误信息，无法获取音频，请稍后重试。");

    private static bool IsRecordingErrorType(string? mediaType) =>
        mediaType != null && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase));

    private static async ValueTask<int> ReadRecordingStartAsync(Stream input, Memory<byte> buffer, CancellationToken token)
    {
        // 存储节点也可能省略类型或返回通用二进制类型。仅疑似文本时补读有限前缀，兼容分段响应。
        const int prefixLength = 128;
        var prefix = buffer[..prefixLength];
        var count = await input.ReadAsync(prefix, token).ConfigureAwait(false);
        if (count == 0 || prefix.Span[0] != 0xef && !"{[<& \t\r\n"u8.Contains(prefix.Span[0])) return count;
        if (count < prefix.Length)
        {
            var rest = prefix[count..];
            count += await input.ReadAtLeastAsync(rest, rest.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        }
        if (IsRecordingErrorDocument(prefix.Span[..count])) throw RecordingContentError();
        return count;
    }

    private static bool IsRecordingErrorDocument(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(Encoding.UTF8.Preamble)) prefix = prefix[Encoding.UTF8.Preamble.Length..];
        prefix = prefix[Ascii.TrimStart(prefix)];
        if (prefix.StartsWith("&&&START&&&"u8)) return true;
        if (prefix.StartsWith("{"u8) || prefix.StartsWith("["u8))
        {
            // 只检查文档起始结构，提示中不使用服务端正文。
            var reader = new Utf8JsonReader(prefix, isFinalBlock: false, state: default);
            try
            {
                return reader.Read() && reader.Read();
            }
            catch (JsonException)
            {
                return false;
            }
        }
        if (!prefix.StartsWith("<"u8)) return false;
        var end = prefix.IndexOfAny(" \t\r\n>/"u8);
        return end > 1 && Encoding.ASCII.GetString(prefix[1..end]).ToLowerInvariant() is
            "!doctype" or "html" or "head" or "body" or "?xml" or "error";
    }

    private async Task<JsonElement> ReadRecordingBlocksAsync(string path, CloudServiceItem item, CancellationToken token)
    {
        // 列表可能只含普通元数据，保护状态由 block/storage 进一步确认。
        var blocks = await ReadRecordingStorageAsync(path + "/block/storage", token, allowRecordEnvelope: true)
            .ConfigureAwait(false);
        if (blocks.TryGetProperty("kss", out var kss) && kss.ValueKind != JsonValueKind.Null)
        {
            if (kss.ValueKind != JsonValueKind.Object) throw new CloudEncryptionException(isUnconfirmed: true);
            CheckServiceAccess(kss);
        }
        else if (!blocks.TryGetProperty("encryptInfo", out _) && !blocks.TryGetProperty("e2eeStatus", out _))
        {
            throw new CloudEncryptionException(isUnconfirmed: true);
        }
        VerifyRecording(blocks, item);
        return blocks;
    }

    private async Task<Uri> GetRecordingUrlAsync(string path, CloudServiceItem item, CancellationToken token)
    {
        var link = await ReadRecordingStorageAsync(path + "/storage/geturl", token).ConfigureAwait(false);
        VerifyRecording(link, item);
        if (Field(link, "url") is not { Length: > 0 } address)
            throw new CloudRecordingException("小米云服务未提供录音下载地址，可在网页版查看。");
        return Https(address.StartsWith("//", StringComparison.Ordinal) ? "https:" + address : address);
    }

    private async Task<JsonElement> ReadRecordingStorageAsync(string path, CancellationToken token,
        bool allowRecordEnvelope = false)
    {
        var request = FormattableString.Invariant($"{path}?ts={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        try
        {
            return await ReadServiceDataAsync(request, token, allowRecordEnvelope).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            throw RecordingServiceError(path);
        }
    }

    private static CloudRecordingException RecordingServiceError(string path, string? code = null)
    {
        var operation = path switch
        {
            RecordingListPath => "读取录音列表",
            _ when path.EndsWith("/block/storage", StringComparison.Ordinal) => "读取录音的存储信息",
            _ => "获取录音下载地址"
        };
        // 只允许短的正十进制错误码进入提示，服务器正文和地址留在响应中。
        var detail = code is { Length: >= 1 and <= 6 } && code[0] != '0' && code.All(char.IsAsciiDigit)
            ? $"（错误码 {code}）" : "";
        return new CloudRecordingException($"无法{operation}{detail}，请重试或在网页版查看。");
    }

    private static void VerifyRecording(JsonElement data, CloudServiceItem item)
    {
        if (Field(data, "id") is { } id && id != item.Id ||
            Field(data, "fileId") is { } fileId && fileId != item.Id ||
            Field(data, "size") is { } size && Number(size) != item.Size ||
            Sha1(data) is { } hash && !hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("云端录音已变更，请刷新后重试。");
    }

    private static (string Name, string? Description) RecordingName(string name, long size)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0']) >= 0) throw InvalidResponse();
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return (name, null);
        // 从扩展名开始拆分，保留手机文件名里原有的下划线。旧格式缺少时长秒数。
        var fields = name[(dot + 1)..].Split('_', 6);
        if (fields.Length is not (4 or 5) || fields[0].Length == 0 ||
            fields.Skip(1).Any(value => value.Length == 0 || !value.All(char.IsAsciiDigit)))
            return (name, null);

        var kind = fields[^3];
        var type = kind switch
        {
            "1" => "通话录音",
            "2" => "FM 录音",
            "3" => "应用录音",
            _ => "录音机"
        };
        var estimated = fields.Length == 4;
        var seconds = estimated ? EstimateRecordingSeconds(size, kind, fields[0]) : Number(fields[1]);
        var duration = FormattableString.Invariant($"{seconds % 3600 / 60:00}:{seconds % 60:00}");
        if (seconds >= 3600) duration = FormattableString.Invariant($"{seconds / 3600}:{duration}");
        if (estimated) duration = "约 " + duration;
        return (name[..(dot + 1 + fields[0].Length)], $"{type} · {duration}");
    }

    private static long EstimateRecordingSeconds(long size, string kind, string extension)
    {
        var kilobitsPerSecond = (kind, extension.ToLowerInvariant()) switch
        {
            ("1", "mp3") => 8,
            ("2", "mp3") => 32,
            ("0", "amr") => 24,
            ("0", "3gpp") => 160,
            _ => 64
        };
        return size / (kilobitsPerSecond * 125);
    }
}
