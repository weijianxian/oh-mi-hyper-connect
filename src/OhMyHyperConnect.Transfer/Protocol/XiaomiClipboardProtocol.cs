// 报文格式参考 HyperClix 37d8b46 (MIT) 的 message_center、messages/clipboard、
// features/clipboard/{mod,mime,fetch}。仅处理纯文本，省略文件、HTML 和历史记录。
using System.Text;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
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
        if (size < 127)
        {
            raw[5] = (byte)size;
        }
        else
        {
            raw[5] = (byte)(0x80 | (size & 0x7f));
            raw[6] = (byte)(size >> 7);
        }
        if (size > 0) text.Span.CopyTo(raw.AsSpan(raw.Length - size));
        return new MessageCenterNetworkingFrame
        {
            Kind = 4,
            Body = new MessageCenterBody { Raw = ByteString.CopyFrom(raw) },
        }.ToByteArray();
    }

    internal static IReadOnlyList<Advertisement> DecodeTopics(byte[] data)
    {
        if (data.Length > ushort.MaxValue) return [];
        MessageCenterNetworkingFrame frame;
        try { frame = MessageCenterNetworkingFrame.Parser.ParseFrom(data); }
        catch (InvalidProtocolBufferException) { return []; }
        if (frame.Kind != 4 || frame.Body is null) return [];
        var raw = frame.Body.Raw.Span;
        if (raw.IsEmpty || raw[0] != 0) return [];

        var topics = new List<Advertisement>();
        var dynamicClipboard = false;
        var offset = 1;
        while (offset < raw.Length)
        {
            if (raw.Length - offset < 2) return [];
            var id = raw[offset++];
            var baseSize = raw[offset++] >> 4;
            if (raw.Length - offset <= baseSize) return [];
            var metadata = raw.Slice(offset, baseSize);
            offset += baseSize;
            int size = raw[offset++];
            if ((size & 0x80) != 0)
            {
                if (offset == raw.Length || raw[offset] >= 128) return [];
                size = (size & 0x7f) | (raw[offset++] << 7);
            }
            if (raw.Length - offset < size) return [];
            var extended = raw.Slice(offset, size);
            offset += size;

            if (id == 255)
            {
                var name = "topic.name:universalClipboard"u8;
                dynamicClipboard = extended.Length >= 3 + name.Length &&
                    extended[0] == 0 && extended[1] == ClipboardTopic && extended[2] == name.Length &&
                    extended[3..].StartsWith(name);
                continue;
            }
            if (id != ClipboardTopic && !(id == 254 && dynamicClipboard)) continue;
            if (metadata.Length is < 2 or > 8) continue;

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
