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
        CloudService? blockService = null)
    {
        var isBlock = blockService.HasValue;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            var uri = MediaStorageUri(address);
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
            var headers = response.Content.Headers;
            if (isBlock && (headers.ContentLength is { } length && length != limit ||
                headers.NonValidated.Contains("Content-Range") || IsRecordingErrorType(headers.ContentType?.MediaType) ||
                headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))))
                throw InvalidResponse();
            return await ReadLimitedAsync(response.Content, limit, timeout.Token,
                isRecording: blockService == CloudService.Recordings).ConfigureAwait(false);
        }
        throw new InvalidDataException("小米云服务存储节点跳转次数过多。");
    }

    private async Task<long> DownloadProtectedMediaAsync(CloudService service, JsonElement data,
        CloudServiceItem item, Stream destination, CancellationToken token)
    {
        using var record = OpenRecord(service, data);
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

        var blocks = Property(kss, "blocks", JsonValueKind.Array);
        if (blocks.GetArrayLength() > 16384) throw InvalidResponse();
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var storageKey = MediaStorageKey(kss);
        try
        {
            long written = 0;
            foreach (var block in blocks.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                CheckServiceAccess(block);
                var blockSize = Number(Required(block, "size"));
                if (blockSize is <= 0 or > 4 * 1024 * 1024 || blockSize > size - written ||
                    blockSize != size - written && blockSize % 16 != 0)
                    throw InvalidResponse();
                var blockHash = Sha1(block) ?? throw InvalidResponse();
                var address = MediaBlockAddress(block);
                var bytes = await ReadMediaStorageAsync(address, (int)blockSize, token, blockService: service)
                    .ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (bytes.Length != blockSize) throw new CloudContentIntegrityException();
                    record.DecryptBlock(bytes, storageKey);
                    if (!MatchesMediaHash(bytes, blockHash)) throw new CloudContentIntegrityException();
                    sha1.AppendData(bytes);
                    await destination.WriteAsync(bytes, token).ConfigureAwait(false);
                    written += bytes.Length;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }

            token.ThrowIfCancellationRequested();
            record.VerifyEncryptedHash();
            if (written != size || !Convert.ToHexString(sha1.GetHashAndReset()).Equals(expected,
                    StringComparison.OrdinalIgnoreCase))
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

    private static string MediaBlockAddress(JsonElement block)
    {
        // 部分 KSS 清单直接返回单个 url。两种结构都要通过下一步的存储域名和摘要校验。
        JsonElement value;
        if (block.TryGetProperty("urls", out var urls) && urls.ValueKind != JsonValueKind.Null)
        {
            if (urls.ValueKind != JsonValueKind.Array || urls.GetArrayLength() == 0) throw InvalidResponse();
            value = urls[0];
        }
        else value = Property(block, "url", JsonValueKind.String);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } address)
            throw InvalidResponse();
        // KSS 清单可能使用旧式 http 地址。仅将初始地址升级为 HTTPS，重定向不允许降级。
        if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https:" + address[5..];
        return address.StartsWith("//", StringComparison.Ordinal) ? "https:" + address : address;
    }
}
