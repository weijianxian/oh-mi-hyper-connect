// 报文格式参考 HyperClix 37d8b46 (MIT) 的 message_center、messages/clipboard、
// features/clipboard/{mod,mime,fetch}。仅处理纯文本，省略文件、HTML 和历史记录。
using System.Text;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiClipboardProtocol
{
    internal const int MaxTextBytes = ITextClipboard.MaxTextBytes;
    internal const byte TextMime = 236; // text/universal
    private const byte TextAndHtmlMime = 239; // text/universal-both-text-html
    private const int PreviewBytes = 2048;
    private const int AdvancedBytes = 20 * 1024;
    private const byte ClipboardTopic = 2;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal readonly record struct Advertisement(byte Sequence, int TextIndex, string? InlineText);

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

    internal static byte[] EncodeTopic(byte sequence, ByteString text)
    {
        // 单个文本项的基本数据占两字节。较长的文本只发布索引，供对端拉取全文。
        var size = text.Length <= PreviewBytes ? text.Length : 0;
        var raw = new byte[5 + (size < 127 ? 1 : 2) + size];
        raw[0] = 0;
        raw[1] = ClipboardTopic;
        raw[2] = (byte)(0x20 | (sequence & 15));
        raw[3] = (byte)((sequence << 1) | (text.Length >= AdvancedBytes ? 1 : 0));
        raw[4] = TextMime;
        XiaomiMessageCenter.WriteLength(raw.AsSpan(5), size);
        if (size > 0) text.Span.CopyTo(raw.AsSpan(raw.Length - size));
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
            var index = mimes.IndexOfAny(TextMime, TextAndHtmlMime);
            // 恰好 2048 字节可能是截断的预览。混合项的扩展区也不能当作纯文本。
            var inline = !advanced && mimes.Length == 1 && mimes[0] == TextMime &&
                extended.Length is > 0 and < PreviewBytes ? DecodeText(extended) : null;
            topics.Add(new Advertisement(sequence, index, inline));
        }
        return topics;
    }
}
