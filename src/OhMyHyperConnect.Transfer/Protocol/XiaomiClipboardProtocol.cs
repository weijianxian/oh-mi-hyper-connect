// 报文格式参考 HyperClix 37d8b46 (MIT) 的 message_center、messages/clipboard、
// features/clipboard/{mod,mime,fetch}，以及 xiaomi-interconnect da220f1 的 topic_payload.rs。
using System.Buffers.Binary;
using System.Text;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiClipboardProtocol
{
    internal const int MaxTextBytes = ITextClipboard.MaxTextBytes;
    internal const byte TextMime = 236; // text/universal
    internal const byte HtmlMime = 237; // text/universal-html
    private const byte TextAndHtmlMime = 239; // text/universal-both-text-html
    internal const byte BmpMime = 0x97;
    internal const byte JpegMime = 0x9b;
    internal const byte PngMime = 0x9d;
    internal const byte MsBmpMime = 0xaa;
    internal const byte UniversalBmpMime = 0xee;
    internal const byte AnyImageMime = 0xf0;
    internal const string ImageName = "clipboard.png";
    internal const int PreviewBytes = 2048;
    private const int AdvancedBytes = 20 * 1024;
    private const byte ClipboardTopic = 2;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal readonly record struct Advertisement(byte Sequence, int TextIndex, string? InlineText,
        int HtmlIndex = -1, string? InlineHtml = null, int ImageIndex = -1, byte ImageMime = 0);

    // 同一条公告只发布一张图片，或一个含文本和可选 HTML 的条目。
    internal sealed record Publication(ByteString? Text, ByteString? Html, ReadOnlyMemory<byte> Png,
        ClipboardTextSend? Manual = null);

    internal static Publication? EncodeContent(ClipboardContent content)
    {
        if (!content.Image.IsEmpty)
            return content.Image.Length <= ClipboardContent.MaxImageBytes && IsPng(content.Image.Span)
                ? new(null, null, content.Image) : null;
        var text = content.Text == null ? null : EncodeText(content.Text);
        var html = content.Html == null ? null : EncodeText(content.Html);
        return text == null && html == null ? null : new(text, html, default);
    }

    internal static bool IsPng(ReadOnlySpan<byte> data) =>
        data is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..];

    internal static ByteString? EncodeText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextBytes || text.Contains('\0'))
            return null;
        try
        {
            if (Utf8.GetByteCount(text) > MaxTextBytes) return null;
            return ByteString.CopyFrom(text, Utf8);
        }
        catch (EncoderFallbackException) { return null; }
    }

    internal static string? DecodeText(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaxTextBytes || data.Contains((byte)0)) return null;
        try { return Utf8.GetString(data); }
        catch (DecoderFallbackException) { return null; }
    }

    internal static byte[] EncodeTopic(byte sequence, Publication item)
    {
        if (!item.Png.IsEmpty)
            return EncodeTopic(sequence, PngMime, Encoding.UTF8.GetBytes(ImageName), advanced: false);
        if (item.Html == null) return EncodeTopic(sequence, item.Text!);
        // 组合项的两种正文共用同一下标，分别按 236 和 237 拉取。
        return item.Text == null
            ? EncodeTopic(sequence, HtmlMime, item.Html.Span, item.Html.Length >= AdvancedBytes)
            : EncodeTopic(sequence, TextAndHtmlMime, [], item.Html.Length >= AdvancedBytes);
    }

    internal static byte[] EncodeTopic(byte sequence, ByteString text) =>
        EncodeTopic(sequence, TextMime, text.Span, text.Length >= AdvancedBytes);

    private static byte[] EncodeTopic(byte sequence, byte mime, ReadOnlySpan<byte> preview, bool advanced)
    {
        var size = preview.Length <= PreviewBytes ? preview.Length : 0;
        var raw = new byte[5 + (size < 127 ? 1 : 2) + size];
        raw[0] = 0;
        raw[1] = ClipboardTopic;
        raw[2] = (byte)(0x20 | (sequence & 15));
        raw[3] = (byte)((sequence << 1) | (advanced ? 1 : 0));
        raw[4] = mime;
        XiaomiMessageCenter.WriteLength(raw.AsSpan(5), size);
        if (size > 0) preview.CopyTo(raw.AsSpan(raw.Length - size));
        return XiaomiMessageCenter.Wrap(raw);
    }

    internal static IReadOnlyList<Advertisement> DecodeTopics(byte[] data) =>
        DecodeAdvertisements(XiaomiMessageCenter.Decode(data, "", ""));

    internal static IReadOnlyList<Advertisement> DecodeAdvertisements(IReadOnlyList<XiaomiMessageCenter.Topic> records)
    {
        var topics = new List<Advertisement>();
        foreach (var record in records)
        {
            if (record.Name != XiaomiMessageCenter.Clipboard) continue;
            var metadata = record.Metadata.Span;
            if (metadata.Length is < 2 or > 8) continue;
            var extended = record.Data.Span;
            var sequence = (byte)(metadata[0] >> 1);
            var advanced = (metadata[0] & 1) != 0;
            var mimes = metadata[1..];
            // 每个 MIME 项按自己的下标拉取；组合项同时提供文本和 HTML。
            var text = -1;
            var html = -1;
            for (var index = 0; index < mimes.Length; index++)
            {
                switch (mimes[index])
                {
                    case TextMime: text = index; break;
                    case HtmlMime: html = index; break;
                    case TextAndHtmlMime: text = index; html = index; break;
                }
            }
            var image = mimes.IndexOfAny([PngMime, JpegMime, BmpMime, MsBmpMime, UniversalBmpMime, AnyImageMime]);
            string? inlineText = null;
            string? inlineHtml = null;
            if (!advanced && extended.Length > 0)
            {
                if (mimes.Length == 1 && extended.Length < PreviewBytes)
                {
                    if (mimes[0] == TextMime) inlineText = DecodeText(extended);
                    else if (mimes[0] == HtmlMime) inlineHtml = DecodeText(extended);
                }
                else if (mimes.Length > 1 && extended.Length <= PreviewBytes)
                    TryDecodeMultiInline(mimes, extended, text, html, out inlineText, out inlineHtml);
            }
            topics.Add(new Advertisement(sequence, text, inlineText, html, inlineHtml, image,
                image < 0 ? (byte)0 : mimes[image]));
        }
        return topics;
    }

    private static bool TryDecodeMultiInline(ReadOnlySpan<byte> mimes, ReadOnlySpan<byte> data,
        int text, int html, out string? inlineText, out string? inlineHtml)
    {
        inlineText = null;
        inlineHtml = null;
        string? parsedText = null;
        string? parsedHtml = null;
        var indexes = new HashSet<uint>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 8) return false;
            var index = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            offset += 8;
            if (index >= mimes.Length || length > data.Length - offset || !indexes.Add(index)) return false;
            if (length == 0) continue;
            var value = DecodeText(data.Slice(offset, (int)length));
            offset += (int)length;
            if (value == null) return false;
            if (index == text && mimes[(int)index] == TextMime) parsedText = value;
            else if (index == html && mimes[(int)index] == HtmlMime) parsedHtml = value;
        }
        inlineText = parsedText;
        inlineHtml = parsedHtml;
        return true;
    }
}
