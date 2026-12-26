// 独立实现。分块存储字段参考 xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.8）。
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private static Uri MediaStorageUri(string address)
    {
        var uri = Https(address);
        if (uri.IdnHost is Service or "cn.i.mi.com" || InDomain(uri, AccountHost) ||
            !StorageDomains.Any(domain => InDomain(uri, domain)))
            throw new InvalidDataException("小米云服务存储节点不受信任。");
        return uri;
    }

    // 缩略图、存储回调和媒体块都由地址自身授权。每次重定向都重新核对目标，不带登录票据。
    private async Task<byte[]> ReadMediaStorageAsync(string address, int limit, CancellationToken token,
        bool isBlock = false, bool fullRecording = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            var uri = MediaStorageUri(address);
            if (redirects == 0 || isBlock) timeout.CancelAfter(TimeSpan.FromSeconds(45));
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
            {
                if (isBlock) throw new HttpRequestException("媒体分块地址已失效。", null, response.StatusCode);
                throw new CloudItemAccessException();
            }
            RequireOk(response);
            if (!isBlock)
                return await ReadLimitedAsync(response.Content, limit, timeout.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var validRange = fullRecording
                ? IsValidRecordingRange(headers, limit)
                : !headers.NonValidated.Contains("Content-Range");
            if (headers.ContentLength is { } length && length != limit ||
                !validRange || IsRecordingErrorType(headers.ContentType?.MediaType) ||
                headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw InvalidResponse();
            return await ReadBlockBytesAsync(response.Content, limit, timeout).ConfigureAwait(false);
        }
        throw new InvalidDataException("小米云服务存储节点跳转次数过多。");
    }

    // 已在本地核对长度和摘要的原件只复核远端授权与清单，传 null 时不请求内容。
    private async Task<long> DownloadProtectedMediaAsync(CloudService service, JsonElement data,
        CloudServiceItem item, Stream? destination, CancellationToken token)
    {
        if (!XiaomiCloudRecord.SupportsMedia(Property(data, "encryptInfo", JsonValueKind.Object)))
        {
            if (service == CloudService.Recordings)
                throw new CloudRecordingException("暂不支持这种受保护的录音格式，请在手机上查看。");
            throw new CloudEncryptionException();
        }
        if (item.Size is not long size || size < 0 || item.Sha1 is not { } expected ||
            Field(data, "fileId") is { } fileId && fileId != item.Id)
            throw InvalidResponse();
        var kss = Property(data, "kss", JsonValueKind.Object);
        CheckServiceAccess(kss);
        if (Field(kss, "stat") is not (null or "OK") ||
            Field(kss, "fileId") is { } mediaId && mediaId != item.Id ||
            Field(kss, "size") is { } length && Number(length) != size ||
            Sha1(kss) is { } hash && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();

        var blocks = ReadMediaBlocks(kss, size, token);
        var storageKey = MediaStorageKey(kss);
        try
        {
            using var record = OpenRecord(service, data);
            token.ThrowIfCancellationRequested();
            if (destination == null) return 0;
            var fullRecording = service == CloudService.Recordings && blocks.Count == 1;
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            long written = 0;
            foreach (var block in blocks)
            {
                var bytes = await DownloadMediaBlockAsync(block, fullRecording, token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    record.DecryptBlock(bytes, storageKey);
                    if (!MatchesMediaHash(bytes, block.Hash)) throw new CloudContentIntegrityException();
                    sha1.AppendData(bytes);
                    await destination.WriteAsync(bytes, token).ConfigureAwait(false);
                    written += bytes.Length;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }

            token.ThrowIfCancellationRequested();
            if (written != size) throw new CloudContentIntegrityException();
            record.VerifyEncryptedHash();
            if (!Convert.ToHexString(sha1.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new CloudContentIntegrityException();
            return written;
        }
        finally { CryptographicOperations.ZeroMemory(storageKey); }
    }

    private static bool MatchesMediaHash(ReadOnlySpan<byte> bytes, string hash) =>
        Convert.ToHexString(SHA1.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static byte[] MediaStorageKey(JsonElement kss)
    {
        if (!kss.TryGetProperty("secure_key", out var key)) return [];
        if (key.ValueKind != JsonValueKind.String || key.GetString() is not { Length: 32 } hex ||
            !hex.All(char.IsAsciiHexDigit)) throw InvalidResponse();
        return Convert.FromHexString(hex);
    }
}
