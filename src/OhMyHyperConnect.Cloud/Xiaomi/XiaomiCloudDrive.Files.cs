using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private static string CheckedId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128 ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidDataException("小米云盘条目标识无效。");
        return id;
    }

    private static string ChildrenPath(string parent, int page, int limit) =>
        FormattableString.Invariant($"/drive/v2/user/folders/children?parentId={parent}&pageNo={page}&limit={limit}&type=&order=NAME&reverse=true");

    private static JsonElement Records(JsonElement data, bool isRoot)
    {
        if (IsProtected(data, isRoot))
        {
            if (!isRoot) throw new CloudItemAccessException();
            throw new CloudEncryptionException(isRoot: true);
        }
        return Property(data, data.TryGetProperty("records", out _) ? "records" : "list", JsonValueKind.Array);
    }

    private static long Number(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            ? result : throw InvalidResponse();

    private static string? Sha1(JsonElement data)
    {
        var hash = Field(data, "sha1");
        if (string.IsNullOrEmpty(hash))
            return null;
        if (hash.Length != 40 || !hash.All(char.IsAsciiHexDigit))
            throw InvalidResponse();
        return hash;
    }

    private static bool IsProtected(JsonElement data, bool isRoot = false) =>
        HasProtectionInfo(data, isRoot) || IsProtectionEnabled(data, isRoot);

    private static bool HasProtectionInfo(JsonElement data, bool isRoot)
    {
        if (!data.TryGetProperty("encryptInfo", out var info)) return false;
        return info.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.Object => true,
            JsonValueKind.Null or JsonValueKind.False => false,
            _ => throw new CloudEncryptionException(isUnconfirmed: true, isRoot: isRoot)
        };
    }

    private static bool IsProtectionEnabled(JsonElement data, bool isRoot)
    {
        if (!data.TryGetProperty("e2eeStatus", out var status)) return false;
        if (status.ValueKind == JsonValueKind.String)
        {
            if (status.ValueEquals("close")) return false;
            if (status.ValueEquals("open")) return true;
        }
        throw new CloudEncryptionException(isUnconfirmed: true, isRoot: isRoot);
    }

    private static bool IsProtectedEntry(JsonElement entry, out JsonElement storage)
    {
        entry.TryGetProperty("storage", out storage);
        if (IsProtected(entry)) return true;
        return storage.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => false,
            JsonValueKind.Object => IsProtected(storage),
            _ => throw InvalidResponse()
        };
    }

    private static bool IsRemoved(JsonElement row) =>
        Field(row, "status")?.ToLowerInvariant() is "deleted" or "purged";

    private static bool IsPrivate(JsonElement row) =>
        string.Equals(Field(row, "status"), "hidden", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Field(row, "showStatus"), "HIDDEN", StringComparison.OrdinalIgnoreCase) ||
        Field(row, "privacyStatus") is { } privacy && !privacy.Equals("NORMAL", StringComparison.OrdinalIgnoreCase);

    private static CloudItem ParseItem(JsonElement row, string id)
    {
        var folder = Required(row, "type").Equals("folder", StringComparison.OrdinalIgnoreCase);
        var name = Property(row, "name", JsonValueKind.String).GetString();
        if (string.IsNullOrWhiteSpace(name))
            throw InvalidResponse();
        var size = folder ? 0 : Number(Required(row, "size"));
        var modified = Number(Field(row, "localModifyTime") ?? "0");
        if (modified == 0)
            modified = Number(Field(row, "modifyTime") ?? "0");
        if (modified > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            throw InvalidResponse();
        return new CloudItem(id, name, folder, size, folder ? null : Sha1(row),
            modified == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(modified), Field(row, "revision"));
    }

    private static bool HasMore(JsonElement data, long seen, long? total)
    {
        if (!data.TryGetProperty("hasMore", out var flag))
            return total.HasValue ? seen < total : throw InvalidResponse();
        var more = flag.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => Field(data, "hasMore") switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw InvalidResponse()
            }
        };
        if (total.HasValue && more != (seen < total))
            throw IncompleteList();
        return more;
    }

    private static InvalidDataException IncompleteList() => new("小米云盘目录在分页期间发生变化或返回不完整，请刷新。");

    public Task<CloudDirectoryListing> ListAsync(string? parentId, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var parent = CheckedId(parentId ?? "0");
            var children = new List<CloudItem>();
            var visibleIds = new HashSet<string>(StringComparer.Ordinal);
            var hiddenPages = new HashSet<string>(StringComparer.Ordinal);
            var protectedCount = 0;
            long seen = 0;
            long? total = null;
            for (var page = 1; ; page++)
            {
                var data = await ReadAsync(ChildrenPath(parent, page, 100), token, isItem: parent != "0")
                    .ConfigureAwait(false);
                var rows = Records(data, isRoot: parent == "0");
                if (Field(data, "allCount") is { } count)
                {
                    var reported = Number(count);
                    if (total.HasValue && reported != total)
                        throw IncompleteList();
                    total = reported;
                }
                // 受保护的行仍参与分页和重复校验。已删除和隐藏的行可能没有文件标识。
                seen += rows.GetArrayLength();
                if (seen > total)
                    throw IncompleteList();
                var more = HasMore(data, seen, total);
                if (more && rows.GetArrayLength() == 0)
                    throw IncompleteList();
                var previousIds = visibleIds.Count;
                foreach (var row in rows.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (row.ValueKind != JsonValueKind.Object)
                        throw InvalidResponse();
                    if (IsRemoved(row))
                        continue;
                    if (IsPrivate(row))
                    {
                        protectedCount++;
                        continue;
                    }
                    var id = CheckedId(Required(row, "id"));
                    if (id == "0" || id == parent || !visibleIds.Add(id) ||
                        Field(row, "parentId") is { } owner && owner != parent)
                        throw IncompleteList();
                    if (IsProtectedEntry(row, out _))
                    {
                        protectedCount++;
                        continue;
                    }
                    var item = ParseItem(row, id);
                    if (!item.IsFolder && item.Size > 0 && item.Sha1 is null)
                    {
                        try
                        {
                            var detail = await ReadFileDetailAsync(item, parent, token).ConfigureAwait(false);
                            item = item with { Sha1 = detail.Hash };
                        }
                        catch (CloudItemAccessException)
                        {
                            protectedCount++;
                            continue;
                        }
                    }
                    children.Add(item);
                }

                // 全部为隐藏或已删除的行没有可用于去重的 ID，防止服务端一直返回同一页。
                if (previousIds == visibleIds.Count && (more || page > 1))
                {
                    var digest = SHA256.HashData(Encoding.UTF8.GetBytes(rows.GetRawText()));
                    if (!hiddenPages.Add(Convert.ToHexString(digest))) throw IncompleteList();
                }
                if (!more)
                    return new CloudDirectoryListing(children, protectedCount);
            }
        }, cancellationToken);

    private async Task<(string? Hash, JsonElement Storage)> ReadFileDetailAsync(
        CloudItem item, string? parent, CancellationToken token)
    {
        var detail = await ReadAsync("/drive/v2/user/files/" + CheckedId(item.Id), token).ConfigureAwait(false);
        if (IsProtectedEntry(detail, out var storage))
        {
            if (parent != null) throw new CloudItemAccessException();
            throw new CloudEncryptionException();
        }
        if (IsPrivate(detail)) throw new CloudItemAccessException();
        var hash = Sha1(detail) ?? item.Sha1;
        if (IsRemoved(detail) || Required(detail, "id") != item.Id ||
            Field(detail, "type")?.Equals("folder", StringComparison.OrdinalIgnoreCase) == true ||
            parent is not null && Field(detail, "parentId") is { } owner && owner != parent ||
            Number(Required(detail, "size")) != item.Size ||
            item.Revision is not null && Field(detail, "revision") != item.Revision ||
            item.Sha1 is not null && !item.Sha1.Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("云端文件已变更，请刷新目录后重试。");

        return (hash, storage);
    }

    // 网页下载清单有独立的文件保护标记。只检查本次请求的记录，内容地址仍取自已校验的文件详情。
    private async Task VerifyDownloadAsync(CloudItem item, string hash, CancellationToken token)
    {
        var ids = Uri.EscapeDataString($"[\"{CheckedId(item.Id)}\"]");
        var path = $"/drive/v2/user/files/download?ids={ids}&jsonpCallback=download";
        var data = await ReadAsync(path, token).ConfigureAwait(false);
        if (IsProtected(data)) throw new CloudEncryptionException();
        var downloads = Property(data, "downLoads", JsonValueKind.Array);
        if (downloads.GetArrayLength() != 1 || downloads[0].ValueKind != JsonValueKind.Object)
            throw InvalidResponse();
        var download = downloads[0];
        if (IsProtectedEntry(download, out _)) throw new CloudEncryptionException();
        var record = Property(download, "record", JsonValueKind.Object);
        if (IsProtectedEntry(record, out _)) throw new CloudEncryptionException();
        if (IsPrivate(record)) throw new CloudItemAccessException();
        if (IsRemoved(record) || Required(record, "id") != item.Id ||
            Field(download, "fileId") is { } id && id != item.Id ||
            Field(record, "type")?.Equals("folder", StringComparison.OrdinalIgnoreCase) == true ||
            Field(record, "size") is { } size && Number(size) != item.Size ||
            item.Revision != null && Field(record, "revision") is { } revision && revision != item.Revision ||
            Sha1(record) is { } digest && !digest.Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("云端文件已变更，请刷新目录后重试。");
    }

    public Task DownloadAsync(CloudItem item, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(destination);
        if (item.IsFolder || item.Size < 0 || item.Id == "0" || !destination.CanWrite)
            throw new ArgumentException("请指定有效的云盘文件和可写入的目标流。");
        return ExecuteAsync(async token =>
        {
            var (hash, storage) = await ReadFileDetailAsync(item, null, token).ConfigureAwait(false);
            if (hash is not { Length: 40 } || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("云端文件缺少有效的 SHA-1 校验信息。");

            if (storage.ValueKind != JsonValueKind.Object)
                throw InvalidResponse();
            var uri = Https(Required(storage, "downloadUrl"));
            await VerifyDownloadAsync(item, hash, token).ConfigureAwait(false);
            return await DownloadContentAsync(uri, item.Size, item.Sha1 is null ? hash : null, destination, token)
                .ConfigureAwait(false);
        }, cancellationToken);
    }

    private static readonly string[] StorageDomains =
        ["mi.com", "xiaomi.net", "mi-img.com", "miui.com", "xiaomi.com", "ksyun.com", "kssws.ks-cdn.com"];

    private static bool IsDownloadNode(Uri uri) =>
        StorageDomains.Any(domain => InDomain(uri, domain)) && !InDomain(uri, AccountHost);

    private async Task<long> DownloadContentAsync(
        Uri uri, long size, string? detailHash, Stream destination, CancellationToken token, string? meta = null,
        bool isRecording = false)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!IsDownloadNode(uri))
                throw DataError(CloudRecordingDataError.DownloadAddress, "小米云盘下载节点不受信任。");

            // 云盘和录音的签名链接使用 GET。相册原件的表单仅提交给指定节点，禁止跨站转发。
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            using var response = await SendAsync(uri, idle.Token, meta: meta).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                try
                {
                    if (meta != null || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(uri, location, out var next))
                        throw InvalidResponse();
                    uri = Https(next.AbsoluteUri);
                }
                catch (InvalidDataException) when (isRecording)
                {
                    throw new CloudRecordingException(CloudRecordingDataError.Redirect);
                }
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("云盘下载链接不可用，请重试。", null, response.StatusCode);
            var headers = response.Content.Headers;
            var mediaType = headers.ContentType?.MediaType;
            var wrongLength = headers.ContentLength is { } length && length != size;
            var encoded = headers.ContentEncoding.Any(value =>
                !value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            if (isRecording)
            {
                // 未标类型的错误页也可能带有长度，先识别正文前缀，再于首次写入前拒绝长度不符。
                if (IsRecordingErrorType(mediaType)) throw RecordingContentError();
                if (detailHash == null) throw new CloudRecordingException(CloudRecordingDataError.InvalidMetadata);
                if (!IsValidRecordingRange(headers, size))
                    throw new CloudRecordingException(CloudRecordingDataError.ContentRange);
                if (encoded) throw new CloudRecordingException(CloudRecordingDataError.ContentEncoding);
            }
            else if (meta != null && string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                wrongLength || headers.NonValidated.Contains("Content-Range") || encoded)
                throw new InvalidDataException("云盘下载响应的长度或编码不符。");

            using var input = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            // 快照中的 SHA-1 由 Windows 端统一校验。仅详情独有的摘要需在这里随流校验。
            using var sha1 = detailHash is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var buffer = new byte[64 * 1024];
            long written = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                int count;
                try
                {
                    count = isRecording && written == 0
                        ? await ReadRecordingStartAsync(input, buffer, idle.Token).ConfigureAwait(false)
                        : await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or HttpRequestException)
                {
                    idle.Token.ThrowIfCancellationRequested();
                    throw new HttpRequestException("小米云盘下载中断，请重试。");
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (wrongLength) throw new CloudRecordingException(CloudRecordingDataError.ContentLength);
                if (count == 0)
                    break;
                if (count > size - written)
                    throw DataError(CloudRecordingDataError.ExcessLength, "云盘文件超出预期长度。");
                sha1?.AppendData(buffer, 0, count);
                await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                written += count;
            }
            if (written != size)
                throw DataError(CloudRecordingDataError.Truncated, "云盘文件长度或 SHA-1 校验失败。");
            if (sha1 is not null &&
                !Convert.ToHexString(sha1.GetHashAndReset()).Equals(detailHash, StringComparison.OrdinalIgnoreCase))
                throw DataError(CloudRecordingDataError.Checksum, "云盘文件长度或 SHA-1 校验失败。");
            return written;
        }
        throw DataError(CloudRecordingDataError.Redirect, "小米云盘下载跳转次数过多。");

        Exception DataError(CloudRecordingDataError reason, string message) =>
            isRecording ? new CloudRecordingException(reason) : new InvalidDataException(message);
    }
}
