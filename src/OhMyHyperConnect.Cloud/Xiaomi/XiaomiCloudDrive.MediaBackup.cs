using System.Globalization;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudMediaAccess
{
    // 列表的 sortTime 仍用于原有排序。缺少 dateTaken 时才采用相册提供的排序日期。
    private static DateTimeOffset? GalleryTakenAt(JsonElement row)
    {
        return ReadTime("dateTaken") ?? ReadTime("sortTime");

        DateTimeOffset? ReadTime(string field) =>
            row.TryGetProperty(field, out var raw) && raw.ValueKind is JsonValueKind.String or JsonValueKind.Number &&
            long.TryParse(raw.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
            value > 0 && value <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;
    }

    Task ICloudMediaAccess.VerifyMediaAccessAsync(CloudService service, CloudServiceItem item,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        if (item.Id == "0" || item.Size is null or < 0 || item.Sha1 is not { Length: 40 } hash ||
            !hash.All(char.IsAsciiHexDigit))
            throw InvalidResponse();
        if (service == CloudService.Gallery)
            return await ReadGalleryOriginalAsync(item, null, token).ConfigureAwait(false);
        if (service != CloudService.Recordings) throw new CloudItemAccessException();

        var path = $"{RecorderPath}/file/{CheckedId(item.Id)}";
        var blocks = await ReadRecordingBlocksAsync(path, item, token).ConfigureAwait(false);
        if (HasRecordEnvelope(blocks))
            return await DownloadProtectedMediaAsync(service, blocks, item, null, token).ConfigureAwait(false);
        if (item.IsProtected) throw new CloudEncryptionException(isUnconfirmed: true);
        var uri = await GetRecordingUrlAsync(path, item, token).ConfigureAwait(false);
        if (!StorageDomains.Any(domain => InDomain(uri, domain)) || InDomain(uri, AccountHost))
            throw InvalidResponse();
        return 0L;
    }, cancellationToken);

    // 传入空目标时只完成详情、存储回调或受保护清单的复核，不请求原件字节。
    private async Task<long> ReadGalleryOriginalAsync(CloudServiceItem item, Stream? destination, CancellationToken token)
    {
        var source = CurrentGallerySource(item);
        if (source?.Service != CloudService.Gallery) throw new CloudItemAccessException();
        if (item.Size is not { } size || item.Sha1 is not { } hash)
            throw new InvalidDataException("相册原件缺少长度或 SHA-1 校验信息。");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var kind = item.IsVideo ? "video" : "image";
        var id = CheckedId(item.Id);
        var blocksPath = FormattableString.Invariant($"/gallery/{kind}/storage?id={id}&ts={now}");
        var path = item.IsProtected
            ? blocksPath
            : FormattableString.Invariant($"/gallery/storage?ts={now}&id={id}&callBack=download");
        var data = await ReadServiceResponseAsync(path, token).ConfigureAwait(false);
        var access = VerifyGalleryStorage(data, item, source, allowRecordEnvelope: true);
        var needsBlocks = item.IsProtected || access != GalleryAccess.Plain;
        // 普通存储接口可能只返回加密标记或部分存储信息，需从对应原件接口取得完整信封和清单。
        if (!item.IsProtected && needsBlocks && (access != GalleryAccess.Record || !HasGalleryBlockList(data)))
        {
            data = await ReadServiceResponseAsync(blocksPath, token).ConfigureAwait(false);
            access = VerifyGalleryStorage(data, item, source, allowRecordEnvelope: true);
        }
        if (access == GalleryAccess.Record)
            return await DownloadProtectedMediaAsync(CloudService.Gallery, data, item, destination, token)
                .ConfigureAwait(false);
        if (needsBlocks) throw new CloudEncryptionException(isUnconfirmed: true);
        var bytes = await ReadMediaStorageAsync(Required(data, "url"), 64 * 1024, token).ConfigureAwait(false);
        var payload = ParseGalleryCallback(bytes);
        VerifyGalleryStorage(payload, item, source);
        var uri = MediaStorageUri(Property(payload, "url", JsonValueKind.String).GetString()!);
        var meta = Property(payload, "meta", JsonValueKind.String).GetString();
        if (string.IsNullOrWhiteSpace(meta) || meta.Any(char.IsControl)) throw InvalidResponse();
        return destination == null ? 0 :
            await DownloadContentAsync(uri, size, hash, destination, token, meta).ConfigureAwait(false);
    }

    private static bool HasGalleryBlockList(JsonElement data) =>
        data.TryGetProperty("kss", out var kss) && kss.ValueKind == JsonValueKind.Object &&
        kss.TryGetProperty("blocks", out var blocks) && blocks.ValueKind != JsonValueKind.Null;
}
