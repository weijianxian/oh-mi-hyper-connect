using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace OhMyHyperConnect.Core.Cloud;

public sealed partial class CloudLibrary
{
    private readonly ConditionalWeakTable<CloudNoteImage, CloudServiceItem> _noteImageOwners = new();

    public Task<CloudNoteDocument> ReadNoteWithImagesAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            if (ServiceOf(item) != CloudService.Notes) throw new CloudItemAccessException();
            if (item.IsProtected || _services is not ICloudNoteImages reader)
                return new CloudNoteDocument(await _services.ReadNoteAsync(item, token).ConfigureAwait(false), []);

            var document = await reader.ReadNoteWithImagesAsync(item, token).ConfigureAwait(false);
            var end = 0;
            foreach (var image in document.Images)
            {
                token.ThrowIfCancellationRequested();
                if (image.Offset < end || image.Offset > document.Text.Length - CloudNoteImage.Marker.Length ||
                    !document.Text.AsSpan(image.Offset).StartsWith(CloudNoteImage.Marker, StringComparison.Ordinal) ||
                    !ReferenceEquals(_noteImageOwners.GetValue(image, _ => item), item))
                    throw new InvalidDataException("笔记图片与正文不匹配。");
                end = image.Offset + CloudNoteImage.Marker.Length;
            }
            return document;
        }, cancellationToken);

    public async Task<byte[]> ReadNoteImageAsync(CloudServiceItem item, CloudNoteImage image,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        try
        {
            return await RunAsync(async token =>
            {
                if (ServiceOf(item) != CloudService.Notes || item.IsProtected || _services is not ICloudNoteImages reader ||
                    !_noteImageOwners.TryGetValue(image, out var owner) || !ReferenceEquals(owner, item))
                    throw new CloudNoteImageException("请重新打开笔记后查看图片。");
                bytes = await reader.ReadNoteImageAsync(item, image, token).ConfigureAwait(false);
                return bytes;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 下载完成后、RunAsync 再次核对会话前仍可能取消，未交付的数组由此处清理。
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }
}
