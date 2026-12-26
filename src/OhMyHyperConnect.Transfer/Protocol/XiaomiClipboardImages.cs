// 图片清单、内容请求与传输顺序参考 HyperClix 37d8b46、mi-hyperconnect-lite 5aeb69f
// 的 features/clipboard，以及 xiaomi-interconnect da220f1 的 continuity/channel_rpc/client.rs。
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardImageFrames;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiClipboardImages
{
    internal const ulong InfoRequest = 1;
    private const ulong InfoResponse = 3;
    internal const ulong ContentRequest = 4;
    private const ulong ContentFailure = 5;

    internal static async Task<ClipboardContent?> FetchAsync(IXiaomiMediaChannel channel,
        Advertisement ad, CancellationToken token)
    {
        if (channel is not IXiaomiClipboardMedia { ClipboardPackets: { } packets }) return null;
        var query = new ClipboardImageControl
        {
            Kind = InfoRequest, Query = new ClipboardImageQuery { Sequence = ad.Sequence }
        };
        await channel.SendAsync(query.ToByteArray(), token);
        var bytes = await channel.ReceiveAsync(token);
        if (bytes.Length is 0 or > XiaomiClipboard.MaxMediaBytes) return null;
        var reply = ClipboardImageControl.Parser.ParseFrom(bytes);
        if (reply.Kind != InfoResponse || reply.Listing is not { Status: 0 } listing ||
            listing.Sequence != ad.Sequence || listing.Entries.Count > 7) return null;

        // 有些系统只在随后的 SDK 帧中提供单张图片的长度。只允许第 0 项使用这种空清单。
        int listedSize = 0;
        var indexes = new HashSet<ulong>();
        foreach (var entry in listing.Entries)
        {
            if (entry.Index >= 7 || !indexes.Add(entry.Index)) return null;
            if (entry.Index != (ulong)ad.ImageIndex) continue;
            if (entry.Metadata is not { } metadata || metadata.Size is 0 or > ClipboardContent.MaxImageBytes ||
                metadata.Name.Length > 1024) return null;
            listedSize = (int)metadata.Size;
        }
        if (listedSize == 0 && (ad.ImageIndex != 0 || listing.Entries.Count != 0)) return null;

        var request = new ClipboardImageControl
        {
            Kind = ContentRequest,
            Request = new ClipboardImageRequest { Sequence = ad.Sequence, Item = (ulong)ad.ImageIndex }
        };
        await channel.SendAsync(request.ToByteArray(), token);
        var offer = await packets.ReceiveAsync(token);
        try
        {
            var (size, mime, streamed) = ReadOffer(offer, listedSize, ad.ImageMime);
            var image = new byte[size];
            await packets.SendAsync(Event(offer.Id, Accepted), token);
            await ReceiveImageAsync(packets, offer.Id, image, streamed, token);
            if (!MatchesMime(image, mime)) throw new InvalidDataException("剪贴板图片格式不匹配。");
            await packets.SendAsync(Event(offer.Id, Completed), token);
            return new ClipboardContent(image: image);
        }
        catch (InvalidDataException) when (offer.Kind == 2 && !token.IsCancellationRequested)
        {
            await packets.SendAsync(Event(offer.Id, Failed), token);
            return null;
        }
    }

    private static async Task ReceiveImageAsync(XiaomiClipboardPackets packets, uint id, byte[] image,
        bool streamed, CancellationToken token)
    {
        int written = 0;
        int preambles = 0;
        while (true)
        {
            var packet = await packets.ReceiveAsync(token);
            if (IsEvent(packet, id, Completed)) break;
            var (offset, data) = ReadChunk(packet, id);
            if (data.Length == 0)
            {
                if (written == image.Length && offset == written) break;
                if (written == 0 && (offset == 0 || offset == image.Length) && ++preambles <= 4) continue;
                throw new InvalidDataException("剪贴板图片的结束位置无效。");
            }
            if (offset != written || data.Length > image.Length - written)
                throw new InvalidDataException("剪贴板图片分块不连续。");
            data.CopyTo(image, written);
            written += data.Length;
        }
        if (written != image.Length) throw new InvalidDataException("剪贴板图片不完整。");
    }

    private static bool MatchesMime(ReadOnlySpan<byte> image, byte mime) =>
        (mime is PngMime or AnyImageMime && IsPng(image)) ||
        (mime is JpegMime or AnyImageMime && image is [0xff, 0xd8, 0xff, ..]) ||
        (mime is BmpMime or AnyImageMime && image.StartsWith("BM"u8));

    internal static async Task ServeAsync(IXiaomiMediaChannel channel, XiaomiClipboardCache cache,
        byte[] data, CancellationToken token)
    {
        var control = ClipboardImageControl.Parser.ParseFrom(data);
        var packets = (channel as IXiaomiClipboardMedia)?.ClipboardPackets;
        if (control.Kind == InfoRequest && control.Query is { } query)
        {
            var listing = new ClipboardImageListing { Sequence = query.Sequence };
            if (packets != null && cache.FindItem(query.Sequence) is { Png.IsEmpty: false } item)
            {
                listing.Entries.Add(new ClipboardImageEntry
                {
                    Index = 0,
                    Metadata = new ClipboardImageMetadata
                    {
                        Name = ByteString.CopyFromUtf8(ImageName), Size = (ulong)item.Png.Length
                    }
                });
            }
            else listing.Status = 1;
            var reply = new ClipboardImageControl { Kind = InfoResponse, Listing = listing };
            await channel.SendAsync(reply.ToByteArray(), token);
        }
        else if (control.Kind == ContentRequest && control.Request is { } request)
        {
            if (packets != null && request.Item == 0 && cache.FindItem(request.Sequence) is { Png.IsEmpty: false } item)
            {
                await SendImageAsync(packets, item.Png, token);
                return;
            }
            var failure = new ClipboardImageFailure { Sequence = request.Sequence, Item = request.Item, Status = 1 };
            var reply = new ClipboardImageControl { Kind = ContentFailure, Failure = failure };
            await channel.SendAsync(reply.ToByteArray(), token);
        }
    }

    private static async Task SendImageAsync(XiaomiClipboardPackets packets, ReadOnlyMemory<byte> png,
        CancellationToken token)
    {
        await packets.SendAsync(Offer(png.Length), token);
        if (!IsEvent(await packets.ReceiveAsync(token), 0, Accepted))
            throw new InvalidDataException("手机未接受剪贴板图片。");

        // 发送期间只保留一个读取任务。对端提前撤回时停止投递后续分块。
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var result = packets.ReceiveAsync(stop.Token);
        try
        {
            for (int offset = 0; offset < png.Length; offset += ChunkSize)
            {
                if (result.IsCompleted) throw new InvalidDataException("手机提前结束了图片传输。");
                int length = Math.Min(ChunkSize, png.Length - offset);
                await packets.SendAsync(Data(offset, png.Span.Slice(offset, length)), token);
            }
            await packets.SendAsync(Event(0, Completed), token);
            if (!IsEvent(await result, 0, Completed)) throw new InvalidDataException("手机未确认图片传输。");
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)result).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
