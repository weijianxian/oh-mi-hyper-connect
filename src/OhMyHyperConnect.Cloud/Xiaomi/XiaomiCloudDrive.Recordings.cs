// 独立实现。录音接口字段和分页约定参考 micloud-cli 8f7f043（AGPL-3.0-only）docs/recording-api.md。
using System.Collections.Immutable;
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
            var invalidIds = new HashSet<string>(StringComparer.Ordinal);
            var restrictedIds = new HashSet<string>(StringComparer.Ordinal);
            var removedIds = new HashSet<string>(StringComparer.Ordinal);
            var verificationIds = new HashSet<string>(StringComparer.Ordinal);
            var hasIntegrityFailure = false;
            var restrictedWithoutId = 0;
            var invalidWithoutId = 0;
            var malformed = false;
            foreach (var row in rows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object)
                {
                    invalidWithoutId++;
                    continue;
                }

                var id = RecordingListId(row);
                var removed = IsRemoved(row);
                if (removed || !CheckServiceAccess(row, skipRestricted: true, allowRecordEnvelope: true))
                {
                    ValidateRecordingFlags(row);
                    if (row.TryGetProperty("storage", out var storage) && storage.ValueKind != JsonValueKind.Null)
                        ValidateRecordingFlags(storage);
                    if (id != null)
                        (removed ? removedIds : restrictedIds).Add(id);
                    else if (!removed)
                        restrictedWithoutId++;
                    continue;
                }
                if (id == null)
                {
                    invalidWithoutId++;
                    continue;
                }

                // 归属和保护状态已单独检查。无效元数据只排除该 ID 的全部副本。
                CloudServiceItem item;
                try { item = ParseRecordingItem(row, id); }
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
                catch (InvalidDataException)
                {
                    malformed = true;
                    invalidIds.Add(id);
                    continue;
                }
                if (itemIndices.TryAdd(id, items.Count))
                {
                    items.Add(item);
                    continue;
                }

                // 展示字段沿用首条。原件大小或摘要冲突时，任一副本都不能作为下载依据。
                var index = itemIndices[id];
                var first = items[index];
                if (first.Size != item.Size || first.Sha1 != item.Sha1)
                    invalidIds.Add(id);
                else if (item.IsProtected && !first.IsProtected)
                    items[index] = first with { IsProtected = true };
            }

            // 同页任一副本被限制或删除即撤下该 ID，偏移量仍按原始行数计算。
            verificationIds.ExceptWith(removedIds);
            verificationIds.ExceptWith(restrictedIds);
            restrictedIds.UnionWith(verificationIds);
            invalidIds.ExceptWith(removedIds);
            invalidIds.ExceptWith(restrictedIds);
            var exclusions = ImmutableDictionary.CreateBuilder<string, CloudRecordingExclusion>(StringComparer.Ordinal);
            foreach (var id in invalidIds) exclusions[id] = CloudRecordingExclusion.Invalid;
            foreach (var id in removedIds) exclusions[id] = CloudRecordingExclusion.Removed;
            // 同一 ID 同时存在删除和受限副本时，沿用原来的受限计数。
            foreach (var id in restrictedIds) exclusions[id] = CloudRecordingExclusion.Restricted;
            items.RemoveAll(item => exclusions.ContainsKey(item.Id));
            // 没有任何可用记录且元数据缺失时仍报告原始数据错误，避免整页损坏显示成空列表。
            if (items.Count == 0 && restrictedIds.Count == 0 && restrictedWithoutId == 0 &&
                (invalidWithoutId > 0 || malformed && invalidIds.Count > 0))
                throw InvalidResponse();
            var next = count == RecordingPageSize ? (offset + count).ToString(CultureInfo.InvariantCulture) : null;
            return new CloudServicePage(items, next, restrictedIds.Count + restrictedWithoutId)
            {
                RequiresVerification = verificationIds.Count > 0,
                HasIntegrityFailure = hasIntegrityFailure,
                InvalidCount = invalidIds.Count + invalidWithoutId,
                RecordingExclusions = exclusions.ToImmutable()
            };
        }, cancellationToken);

    private static string? RecordingListId(JsonElement row)
    {
        try
        {
            var id = CheckedId(Required(row, "id"));
            return id == "0" ? null : id;
        }
        catch (InvalidDataException) { return null; }
    }

    private CloudServiceItem ParseRecordingItem(JsonElement row, string id)
    {
        if (Field(row, "parent_id") is { } parent && parent != "0" ||
            Field(row, "type") is { } type && !type.Equals("file", StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
        var isProtected = HasRecordEnvelope(row);
        if (isProtected)
        {
            using var record = OpenRecord(CloudService.Recordings, row);
        }

        var size = Number(Required(row, "size"));
        // 跨页查找按记录值比较，统一摘要大小写后再构造列表原件。
        var hash = Sha1(row)?.ToLowerInvariant() ?? throw InvalidResponse();
        var modified = ReadTime("modify_time") ?? ReadTime("create_time");
        var (name, recording) = RecordingName(row, size, modified);
        return new CloudServiceItem(id, name, modified, size, hash, RecordingDescription(recording))
        {
            IsProtected = isProtected,
            Recording = recording
        };

        DateTimeOffset? ReadTime(string field)
        {
            try { return ServiceTime(row, field); }
            catch (InvalidDataException) { return null; }
        }
    }

    private static void ValidateRecordingFlags(JsonElement data)
    {
        // 已排除的副本也要逐项核对，避免前一个明确标记掩盖后一个未知状态。
        if (data.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        _ = HasProtectionInfo(data, isRoot: false);
        _ = IsProtectionEnabled(data, isRoot: false);
    }

    // 桌面经 ICloudServices 取得分类提示。直接使用适配器的旧调用方仍可捕获 InvalidDataException。
    Task ICloudServices.DownloadRecordingAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken) =>
        DownloadRecordingCoreAsync(item, destination, cancellationToken);

    public Task DownloadRecordingAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken) =>
        PreserveRecordingErrorsAsync(DownloadRecordingCoreAsync(item, destination, cancellationToken));

    private static async Task PreserveRecordingErrorsAsync(Task download)
    {
        try { await download.ConfigureAwait(false); }
        catch (CloudRecordingException error) when (error.DataError.HasValue)
        {
            throw new InvalidDataException(error.Message, error);
        }
    }

    private Task DownloadRecordingCoreAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(destination);
        if (item.Id == "0" || item.Size is not long size || size < 0 || !destination.CanWrite)
            throw new ArgumentException("请指定有效的录音和可写入的目标流。");
        return ExecuteAsync(async token =>
        {
            if (item.Sha1 is not { Length: 40 } hash || !hash.All(char.IsAsciiHexDigit))
                throw new CloudRecordingException(CloudRecordingDataError.InvalidMetadata);

            string path;
            try { path = $"{RecorderPath}/file/{CheckedId(item.Id)}"; }
            catch (InvalidDataException) { throw new CloudRecordingException(CloudRecordingDataError.InvalidMetadata); }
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
        try
        {
            if (Field(link, "url") is not { Length: > 0 } address)
                throw new CloudRecordingException("小米云服务未提供录音下载地址，可在网页版查看。");
            var uri = Https(address.StartsWith("//", StringComparison.Ordinal) ? "https:" + address : address);
            if (!IsDownloadNode(uri)) throw new CloudRecordingException(CloudRecordingDataError.DownloadAddress);
            return uri;
        }
        catch (InvalidDataException)
        {
            throw new CloudRecordingException(CloudRecordingDataError.DownloadAddress);
        }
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
            RecordingTrashPath => "读取最近删除的录音",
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
        try
        {
            if (Field(data, "id") is { } id && id != item.Id ||
                Field(data, "fileId") is { } fileId && fileId != item.Id ||
                Field(data, "size") is { } size && Number(size) != item.Size ||
                Sha1(data) is { } hash && !hash.Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new CloudRecordingException(CloudRecordingDataError.MetadataChanged);
        }
        catch (InvalidDataException)
        {
            throw new CloudRecordingException(CloudRecordingDataError.InvalidMetadata);
        }
    }

    private static (string Name, CloudRecordingInfo Info) RecordingName(JsonElement row, long size,
        DateTimeOffset? modified)
    {
        var name = Property(row, "name", JsonValueKind.String).GetString();
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0']) >= 0) throw InvalidResponse();
        var dot = name.LastIndexOf('.');
        var title = dot > 0 ? name[..dot] : name;
        // 仅类型码允许负数。旧格式省略时长，手机文件名本身可包含下划线和点。
        var fields = dot > 0 ? name[(dot + 1)..].Split('_', 6) : Array.Empty<string>();
        long seconds = 0;
        if (fields.Length is not (4 or 5) || fields[0].Length is < 1 or > 10 ||
            !fields[0].All(char.IsAsciiLetterOrDigit) ||
            fields.Length == 5 && !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) ||
            fields[^3].StartsWith('+') ||
            !int.TryParse(fields[^3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ||
            !long.TryParse(fields[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var fileTime) ||
            fields[^1].Length == 0 || !fields[^1].All(char.IsAsciiDigit))
        {
            var start = RecordingStart(title, modified);
            return (name, new CloudRecordingInfo(CloudRecordingKind.Recorder, start, null, null, false));
        }

        var kind = code switch
        {
            1 => CloudRecordingKind.PhoneCall,
            2 => CloudRecordingKind.Fm,
            3 => CloudRecordingKind.App,
            _ => CloudRecordingKind.Recorder
        };
        var estimated = fields.Length == 4;
        if (estimated) seconds = EstimateRecordingSeconds(size, code, fields[0]);
        var source = kind == CloudRecordingKind.App ? RecordingSource(row, title) : null;
        var recordedAt = RecordingStart(title, modified, fileTime, seconds, estimated);
        var recording = new CloudRecordingInfo(kind, recordedAt, source, seconds, estimated);
        return (name[..(dot + 1 + fields[0].Length)], recording);
    }

    private static string? RecordingDescription(CloudRecordingInfo info)
    {
        if (info.DurationSeconds is not long seconds) return null;
        var duration = FormattableString.Invariant($"{seconds % 3600 / 60:00}:{seconds % 60:00}");
        if (seconds >= 3600) duration = FormattableString.Invariant($"{seconds / 3600}:{duration}");
        if (info.IsDurationEstimated) duration = "约 " + duration;
        return $"{info.KindName} · {duration}";
    }

    private static long EstimateRecordingSeconds(long size, int code, string extension)
    {
        var kilobitsPerSecond = (code, extension.ToLowerInvariant()) switch
        {
            (1, "mp3") => 8,
            (2, "mp3") => 32,
            (0, "amr") => 24,
            (0, "3gpp") => 160,
            _ => 64
        };
        return size / (kilobitsPerSecond * 125);
    }

    private static DateTimeOffset? RecordingStart(string title, DateTimeOffset? modified,
        long fileTime = 0, long seconds = 0, bool estimated = false)
    {
        // 通话和应用录音常以本地开始时间结尾。手机文件时间接近结束时间，云端修改时间另行保留。
        if (title.Length >= 15 && title[^15] == '_' &&
            DateTimeOffset.TryParseExact(title.AsSpan(^14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var stamp) && stamp.Year >= 2000)
            return stamp;

        const long earliest = 946684800000; // 2000-01-01 UTC，排除零值、秒级时间及溢出。
        DateTimeOffset? end = fileTime >= earliest && fileTime <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(fileTime) : null;
        DateTimeOffset? start = end.HasValue && seconds <= (fileTime - earliest) / 1000
            ? DateTimeOffset.FromUnixTimeMilliseconds(fileTime - seconds * 1000) : null;
        if (title.Length > 40 || !title.EndsWith('分')) return start;

        // 录音机标题只精确到分钟。暂停会令按时长反推的时间偏晚，同一分钟内仍保留秒数。
        var reference = end ?? modified;
        var hasYear = title.Contains('年');
        if (!hasYear)
        {
            if (reference == null) return start;
            title = FormattableString.Invariant($"{reference.Value.LocalDateTime.Year}年{title}");
        }
        if (!DateTimeOffset.TryParseExact(title, ["yyyy年M月d日 H点m分", "yyyy年M月d日 tth点m分"],
                CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces,
                out var minute) || minute.Year < 2000) return start;
        if (!hasYear && reference is { } anchor && minute - anchor > TimeSpan.FromDays(1))
            minute = minute.AddYears(-1);
        if (reference is { } latest && minute > latest ||
            end is { } finish && finish - minute > TimeSpan.FromDays(2)) return start;
        if (!estimated && start is { } computed && computed >= minute && computed - minute < TimeSpan.FromMinutes(1))
            return computed;
        return minute;
    }

    private static string? RecordingSource(JsonElement row, string title)
    {
        // 只取“应用名录音 …”中的应用名，忽略联系人、号码和原始附加信息。
        var marker = title.IndexOf("录音", StringComparison.Ordinal);
        if (marker is > 0 and <= 32 && (marker + 2 == title.Length || title[marker + 2] is ' ' or '_'))
        {
            var source = title[..marker];
            if (source.All(char.IsLetterOrDigit) && source.Any(char.IsLetter)) return source;
        }
        if (!row.TryGetProperty("extraInfo", out var extra) || extra.ValueKind != JsonValueKind.String) return null;
        try
        {
            if (extra.GetString() is not { Length: > 0 and <= 4096 } text) return null;
            var info = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("appType", out var appType) ||
                appType.ValueKind != JsonValueKind.Number || !appType.TryGetInt32(out var value)) return null;
            return value switch { 1 => "微信", 2 => "企业微信", _ => null };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // 可选来源无法识别时仍能显示和下载录音。
            return null;
        }
    }
}
