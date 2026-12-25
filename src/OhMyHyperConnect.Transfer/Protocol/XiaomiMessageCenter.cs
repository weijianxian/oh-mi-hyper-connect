using System.Text;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>已认证 Networking 模块 1 的主题记录。整帧通过长度校验后才分发。</summary>
internal static class XiaomiMessageCenter
{
    internal const string Clipboard = "topic.name:universalClipboard";
    internal const string Notifications = "notifi_trans";
    internal const string Assistant = "assistantA2a";
    private const byte Normal = 0;
    private const byte Link = 1;
    private const byte Dynamic = 0xfe;
    private const byte Header = 0xff;
    private const int MaxIncoming = 20_480;

    internal readonly record struct Topic(string Name, byte Sequence,
        ReadOnlyMemory<byte> Metadata, ReadOnlyMemory<byte> Data);

    // 没有匹配记录时只报告固定类别与帧结构，主题原文、寻址和载荷都不进入诊断。
    internal enum DecodeResult { Envelope, Mode, Record, Length, Header, Address, Sequence, Filtered, Unknown, Accepted }
    internal readonly record struct DecodeInfo(DecodeResult Result, ulong Kind = 0, int Mode = -1, int Record = -1);

    internal static byte[] Publish(string name, byte sequence, string source, string destination, ReadOnlySpan<byte> data)
    {
        if (name is not (Notifications or Assistant)) throw new ArgumentException("未知通知主题。", nameof(name));
        if (!IsShortId(source) || !IsShortId(destination)) throw new ArgumentException("设备短标识无效。");
        if (data.Length > 0x3fff) throw new ArgumentOutOfRangeException(nameof(data));

        // 0xff 的扩展区包含主题名、发送方和一个接收方。后随同序号的 0xfe 正文。
        sequence &= 15;
        int headerSize = 3 + name.Length + 9 + 1 + 9;
        var raw = new byte[4 + headerSize + 3 + (data.Length < 127 ? 1 : 2) + data.Length];
        // 超级小爱 8.3.40 通过 MessageDataV2 发布 LINK，baseData 也是单字节 01。
        var mode = name == Assistant ? Link : Normal;
        raw[0] = mode;
        int offset = 1;
        raw[offset++] = Header;
        raw[offset++] = sequence;
        raw[offset++] = (byte)headerSize;
        raw[offset++] = 0;
        raw[offset++] = 2;
        WriteString(name);
        WriteString(source);
        raw[offset++] = 1;
        WriteString(destination);
        raw[offset++] = Dynamic;
        raw[offset++] = (byte)(0x10 | sequence);
        raw[offset++] = mode;
        offset += WriteLength(raw.AsSpan(offset), data.Length);
        data.CopyTo(raw.AsSpan(offset));
        return Wrap(raw);

        void WriteString(string value)
        {
            raw[offset++] = (byte)value.Length;
            offset += Encoding.ASCII.GetBytes(value, raw.AsSpan(offset));
        }
    }

    internal static bool IsShortId(string id) => id.Length == 8 && id.All(Uri.IsHexDigit);

    internal static byte[] Wrap(byte[] raw) => new MessageCenterNetworkingFrame
    {
        Kind = 4,
        Body = new MessageCenterBody { Raw = ByteString.CopyFrom(raw) }
    }.ToByteArray();

    internal static int WriteLength(Span<byte> target, int size)
    {
        if ((uint)size > 0x3fff) throw new ArgumentOutOfRangeException(nameof(size));
        // 127 的规范表示为 FF 00。
        if (size < 127)
        {
            target[0] = (byte)size;
            return 1;
        }
        target[0] = (byte)(0x80 | (size & 0x7f));
        target[1] = (byte)(size >> 7);
        return 2;
    }

    internal static IReadOnlyList<Topic> Decode(ReadOnlySpan<byte> data, string peer, string local) =>
        Decode(data, peer, local, out _);

    internal static IReadOnlyList<Topic> Decode(ReadOnlySpan<byte> data, string peer, string local,
        out DecodeInfo info)
    {
        info = new(DecodeResult.Envelope);
        if (data.Length > ushort.MaxValue) return [];
        MessageCenterNetworkingFrame frame;
        try { frame = MessageCenterNetworkingFrame.Parser.ParseFrom(data); }
        catch (InvalidProtocolBufferException) { return []; }
        info = new(DecodeResult.Envelope, frame.Kind);
        if (frame.Kind != 4 || frame.Body is null) return [];
        var raw = frame.Body.Raw.Memory;
        info = new(DecodeResult.Mode, frame.Kind, raw.IsEmpty ? -1 : raw.Span[0]);
        if (raw.IsEmpty || raw.Span[0] is not (Normal or Link)) return [];

        var topics = new List<Topic>();
        byte? headerSequence = null;
        string? headerName = null;
        bool addressedMiLink = false;
        int offset = 1;
        var ignored = DecodeResult.Unknown;
        while (offset < raw.Length)
        {
            info = new(DecodeResult.Record, frame.Kind, raw.Span[0], raw.Span[offset]);
            if (raw.Length - offset < 2) return [];
            var id = raw.Span[offset++];
            var flags = raw.Span[offset++];
            var sequence = (byte)(flags & 15);
            var baseSize = flags >> 4;
            if (raw.Length - offset <= baseSize) return [];
            var metadata = raw.Slice(offset, baseSize);
            offset += baseSize;
            info = info with { Result = DecodeResult.Length };
            int size = ReadLength(raw.Span, ref offset, id == 2 || headerName == Clipboard);
            if (size < 0 || size > raw.Length - offset) return [];
            var extended = raw.Slice(offset, size);
            offset += size;

            if (id == Header)
            {
                info = info with { Result = DecodeResult.Header };
                if (baseSize != 0 || headerSequence.HasValue) return [];
                headerSequence = sequence;
                headerName = AddressedName(extended.Span, peer, local, out addressedMiLink, out ignored);
                continue;
            }
            var name = id switch
            {
                2 when raw.Span[0] == Normal => Clipboard,
                Dynamic when headerSequence.HasValue => headerName,
                Dynamic => KnownName(metadata.Span),
                _ => null
            };
            if (headerSequence.HasValue && name is Assistant or Notifications &&
                (sequence != headerSequence || baseSize != 1 || metadata.Span[0] != raw.Span[0]))
            {
                info = info with { Result = DecodeResult.Sequence };
                return [];
            }
            if (name != null && (raw.Span[0] == Normal || name == Assistant || addressedMiLink))
                topics.Add(new Topic(name, sequence, metadata, extended));
            else if (name != null) ignored = DecodeResult.Filtered;
            headerSequence = null;
            headerName = null;
            addressedMiLink = false;
        }
        if (headerSequence.HasValue) return [];
        info = info with { Result = topics.Count == 0 ? ignored : DecodeResult.Accepted };
        return topics;
    }

    private static string? AddressedName(ReadOnlySpan<byte> header, string peer, string local,
        out bool addressedMiLink, out DecodeResult ignored)
    {
        addressedMiLink = false;
        ignored = DecodeResult.Header;
        if (header.Length < 3 || header[0] != 0 || header[1] != 2 || header[2] > header.Length - 3) return null;
        var wireName = header.Slice(3, header[2]);
        var name = KnownName(wireName);
        ignored = DecodeResult.Unknown;
        if (name is null or Clipboard) return name;
        var address = header[(3 + header[2])..];
        // 部分版本只携带主题名。存在寻址字段时必须与当前认证链路相符。
        if (address.IsEmpty) return name;
        ignored = DecodeResult.Address;
        if (address.Length < 10 || address[0] != 8 ||
            !Encoding.ASCII.GetString(address.Slice(1, 8)).Equals(peer, StringComparison.OrdinalIgnoreCase)) return null;
        int count = address[9];
        if (address.Length != 10 + count * 9) return null;
        bool forUs = false;
        for (int index = 10; index < address.Length; index += 9)
        {
            if (address[index] != 8) return null;
            var target = Encoding.ASCII.GetString(address.Slice(index + 1, 8));
            if (target.Equals(local, StringComparison.OrdinalIgnoreCase)) forUs = true;
        }
        if (!forUs) return null;
        // MiLink 的 LINK 只接收认证对端明确发给本机的原始主题，别名仅供普通模式使用。
        addressedMiLink = wireName.SequenceEqual("notifi_trans"u8) && IsShortId(peer) && IsShortId(local);
        return name;
    }

    private static string? KnownName(ReadOnlySpan<byte> name)
    {
        if (name.SequenceEqual("topic.name:universalClipboard"u8)) return Clipboard;
        if (name.SequenceEqual("notifi_trans"u8) || name.SequenceEqual("NotificationTrans"u8)) return Notifications;
        if (name.SequenceEqual("assistantA2a"u8)) return Assistant;
        return null;
    }

    private static int ReadLength(ReadOnlySpan<byte> data, ref int offset, bool legacyClipboard)
    {
        int first = data[offset++];
        if (first == 127 && !legacyClipboard) return -1;
        if (first < 128) return first;
        if (offset == data.Length) return -1;
        int second = data[offset++];
        int size = (first & 127) | ((second & 127) << 7);
        if (second < 128) return size >= 127 || legacyClipboard ? size : -1;
        if (offset == data.Length || data[offset++] != 1) return -1;
        size |= 1 << 14;
        return size <= MaxIncoming ? size : -1;
    }
}
