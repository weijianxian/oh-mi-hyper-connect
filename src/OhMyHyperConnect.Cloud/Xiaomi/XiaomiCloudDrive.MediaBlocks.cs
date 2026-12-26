// 节点候选与有限轮换策略参考 mi-cloud-drive 的 Cloud/TransferStorage.cs，按本项目只读存储契约独立实现。
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const int BlockAttempts = 3;
    private sealed record MediaBlock(int Size, string Hash, List<string> Addresses);

    private List<MediaBlock> ReadMediaBlocks(JsonElement kss, long size, CancellationToken token)
    {
        var blocks = Property(kss, "blocks", JsonValueKind.Array);
        if (blocks.GetArrayLength() > 16384) throw InvalidResponse();

        // 先检查整份清单，确认当前客户端可以按顺序读取，再请求验证或下载首块。
        var result = new List<MediaBlock>(blocks.GetArrayLength());
        var remaining = size;
        foreach (var block in blocks.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            CheckServiceAccess(block);
            var length = Number(Required(block, "size"));
            if (length is <= 0 or > 4 * 1024 * 1024 || length > remaining ||
                length != remaining && length % 16 != 0)
                throw InvalidResponse();
            var hash = Sha1(block) ?? throw InvalidResponse();
            result.Add(new MediaBlock((int)length, hash, MediaBlockAddresses(block, token)));
            remaining -= length;
        }
        if (remaining != 0) throw new CloudContentIntegrityException();
        return result;
    }

    private static List<string> MediaBlockAddresses(JsonElement block, CancellationToken token)
    {
        var candidates = new List<string>(BlockAttempts);
        if (block.TryGetProperty("urls", out var urls) && urls.ValueKind != JsonValueKind.Null)
        {
            if (urls.ValueKind != JsonValueKind.Array) throw InvalidResponse();
            foreach (var url in urls.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                AddCandidate(url);
                if (candidates.Count == BlockAttempts) break;
            }
        }
        if (candidates.Count < BlockAttempts && block.TryGetProperty("url", out var single)) AddCandidate(single);
        return candidates.Count != 0 ? candidates : throw InvalidResponse();

        void AddCandidate(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } address) return;
            // 旧式地址只在首次请求前升级为 HTTPS。跳转目标由读取流程逐次核对。
            if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                address = "https:" + address[5..];
            else if (address.StartsWith("//", StringComparison.Ordinal))
                address = "https:" + address;
            try
            {
                var trusted = MediaStorageUri(address).AbsoluteUri;
                if (!candidates.Contains(trusted, StringComparer.Ordinal)) candidates.Add(trusted);
            }
            catch (InvalidDataException) { /* 跳过格式错误或不属于小米存储域的备选节点。 */ }
        }
    }

    private async Task<byte[]> DownloadMediaBlockAsync(MediaBlock block, bool fullRecording, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var address = block.Addresses[attempt % block.Addresses.Count];
            try
            {
                return await ReadMediaStorageAsync(address, block.Size, token, isBlock: true,
                    fullRecording: fullRecording).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt + 1 < BlockAttempts && RetryBlock(error))
            {
                // 此时尚未交给解密器，也未写入目标。取消、权限、限流、格式和完整性错误直接上报。
                token.ThrowIfCancellationRequested();
                await Task.Delay(attempt == 0 ? 300 : 900, token).ConfigureAwait(false);
            }
        }

        static bool RetryBlock(Exception error) => error is OperationCanceledException or
            HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError };
    }

    private static async Task<byte[]> ReadBlockBytesAsync(HttpContent content, int length,
        CancellationTokenSource idle)
    {
        var bytes = new byte[length];
        var complete = false;
        try
        {
            using var input = await content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            var offset = 0;
            while (offset < bytes.Length)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var count = await input.ReadAsync(bytes.AsMemory(offset), idle.Token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                offset += count;
            }
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            if (await input.ReadAsync(new byte[1], idle.Token).ConfigureAwait(false) != 0) throw InvalidResponse();
            idle.Token.ThrowIfCancellationRequested();
            complete = true;
            return bytes;
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            idle.Token.ThrowIfCancellationRequested();
            throw new HttpRequestException("媒体分块读取中断，请稍后重试。");
        }
        finally
        {
            if (!complete) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
