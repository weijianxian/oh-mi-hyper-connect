using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Unicode;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiRecentAppsProtocol
{
    private const byte MessageType = 72;
    private const int HeaderSize = 5;
    internal const int MaxPayload = 2 * 1024 * 1024;
    private const int MaxApps = NotificationApps.MaximumCount;
    private const int MaxNameLength = 128;
    private static readonly MessageParser<ProtoRecentApps> Parser =
        ProtoRecentApps.Parser.WithDiscardUnknownFields(true);

    internal static byte[] Request()
    {
        var query = new ProtoRecentApps { Action = 1 };
        var frame = new byte[HeaderSize + query.CalculateSize()];
        frame[0] = MessageType;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), frame.Length - HeaderSize);
        query.WriteTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    internal static async Task<IReadOnlyList<RecentPhoneApp>> ReadAsync(
        IXiaomiMediaChannel channel, CancellationToken token)
    {
        // 一次查询最多收到一个原样回显和一个应答。帧头、正文及两帧的分界均可落在 SDK 包内。
        var frame = new byte[HeaderSize];
        var filled = 0;
        bool skippedEcho = false;
        try
        {
            while (filled < frame.Length)
            {
                token.ThrowIfCancellationRequested();
                var packet = await channel.ReceiveAsync(token);
                try
                {
                    if (packet.Length == 0) throw new EndOfStreamException("最近应用通道已关闭。");
                    int offset = 0;
                    while (offset < packet.Length)
                    {
                        int count = Math.Min(frame.Length - filled, packet.Length - offset);
                        packet.AsSpan(offset, count).CopyTo(frame.AsSpan(filled));
                        offset += count;
                        filled += count;
                        if (filled < frame.Length) break;

                        if (frame.Length == HeaderSize)
                        {
                            var length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(1));
                            if (frame[0] != MessageType || length is <= 0 or > MaxPayload) throw InvalidResponse();
                            Array.Resize(ref frame, HeaderSize + length);
                        }
                        else if (!skippedEcho && frame.AsSpan(HeaderSize) is [0x10, 0x01])
                        {
                            // 仅跳过字段 2 的规范 action=1，带正文、额外字段或重复动作的帧仍须拒绝。
                            skippedEcho = true;
                            CryptographicOperations.ZeroMemory(frame);
                            frame = new byte[HeaderSize];
                            filled = 0;
                        }
                        else if (offset != packet.Length) throw InvalidResponse();
                    }
                }
                finally { CryptographicOperations.ZeroMemory(packet); }
            }
            token.ThrowIfCancellationRequested();
            return Parse(frame, token);
        }
        catch (EndOfStreamException) when (skippedEcho && filled == 0)
        {
            // 回显只能作为应答的前缀。对端只回显查询就结束时，仍按错误动作处理。
            throw InvalidResponse();
        }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }

    private static IReadOnlyList<RecentPhoneApp> Parse(byte[] frame, CancellationToken token)
    {
        var ambiguousIcons = new bool[MaxApps];
        ProtoRecentApps response;
        try
        {
            CheckShape(frame, ambiguousIcons);
            response = Parser.ParseFrom(frame.AsSpan(HeaderSize));
        }
        catch (InvalidProtocolBufferException) { throw InvalidResponse(); }

        var results = new List<RecentPhoneApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int remainingIconBytes = RecentPhoneApp.MaxTotalIconBytes;
        if (response.Data is { Files.Count: > 0 } data)
        {
            // 图标和包名在同一个 File 内。先按原始下标取标签，再过滤和去重。
            int paired = Math.Min(data.Files.Count, data.Labels.Count);
            for (int i = 0; i < data.Files.Count; i++)
            {
                var file = data.Files[i];
                Add(file.PackageName, i < paired ? data.Labels[i] : null, ambiguousIcons[i] ? null : file.Icon);
            }
        }
        else
        {
            foreach (var info in response.AppInfo) Add(info.PackageName);
        }
        return results.AsReadOnly();

        void Add(ByteString package, RecentAppLabel? label = null, ByteString? icon = null)
        {
            token.ThrowIfCancellationRequested();
            if (package.Length > NotificationApps.MaximumLength || !Utf8.IsValid(package.Span)) return;
            var id = package.ToStringUtf8();
            if (!NotificationApps.IsPackageName(id) || !seen.Add(id)) return;
            var name = DisplayName(label);
            ReadOnlyMemory<byte> png = default;
            if (icon is { Length: > 0 and <= RecentPhoneApp.MaxIconBytes } &&
                icon.Length <= remainingIconBytes && IsStaticPng(icon.Span))
            {
                png = icon.Memory;
                remainingIconBytes -= png.Length;
            }
            results.Add(new RecentPhoneApp(id, name ?? id) { IconPng = png });
        }
    }

    private static bool IsStaticPng(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || png is not [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, ..] ||
            !png[12..16].SequenceEqual("IHDR"u8) ||
            !RecentPhoneApp.IsSupportedIconSize(BinaryPrimitives.ReadUInt32BigEndian(png[16..]),
                BinaryPrimitives.ReadUInt32BigEndian(png[20..]))) return false;

        // 部分 PNG 解码器只暴露动画首帧。按块边界排除 APNG，像素交给宿主的 PNG 解码器校验。
        var chunks = png[33..];
        bool hasData = false;
        while (chunks.Length >= 12)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (size > chunks.Length - 12) return false;
            var type = chunks[4..8];
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("IHDR"u8)) return false;
            if (type.SequenceEqual("IEND"u8)) return hasData && size == 0 && chunks.Length == 12;
            if (type.SequenceEqual("IDAT"u8) && size > 0) hasData = true;
            chunks = chunks[(12 + (int)size)..];
        }
        return false;
    }

    private static string? DisplayName(RecentAppLabel? label)
    {
        if (label is not { Format: 0 } || label.Content.Length > MaxNameLength * 3 ||
            !Utf8.IsValid(label.Content.Span)) return null;
        var name = label.Content.ToStringUtf8();
        if (name.Length > MaxNameLength || string.IsNullOrWhiteSpace(name)) return null;
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069') return null;
        }
        return name.Trim();
    }

    // 在生成的解析器分配重复子消息前限制条数，整帧大小已在收取帧头时核对。
    private static void CheckShape(byte[] frame, Span<bool> ambiguousIcons)
    {
        using var input = new CodedInputStream(frame, HeaderSize, frame.Length - HeaderSize);
        int infos = 0;
        bool hasAction = false, hasData = false;
        ulong action = 0;
        int fields = 0;
        while (!input.IsAtEnd)
        {
            var tag = ReadTag(input, ref fields);
            switch (tag)
            {
                case 10: // data
                    if (hasData) throw InvalidResponse();
                    hasData = true;
                    CheckData(input, ref fields, ambiguousIcons);
                    break;
                case 16: // action
                    if (hasAction) throw InvalidResponse();
                    action = input.ReadUInt64();
                    hasAction = true;
                    break;
                default:
                    if (tag == 26 && ++infos > MaxApps) throw InvalidResponse();
                    input.SkipLastField();
                    break;
            }
        }
        bool hasBody = hasData || infos > 0;
        if (action != 2 && !(action == 0 && hasBody)) throw InvalidResponse();
    }

    private static void CheckData(CodedInputStream input, ref int fields, Span<bool> ambiguousIcons)
    {
        int size = input.ReadLength();
        if (size < 0 || size > MaxPayload) throw InvalidResponse();
        var end = input.Position + size;
        int files = 0, labels = 0;
        while (input.Position < end)
        {
            var item = ReadTag(input, ref fields);
            if (item is not (18 or 26))
            {
                input.SkipLastField();
                continue;
            }
            bool file = item == 18;
            int index = file ? files++ : labels++;
            if (index >= MaxApps) throw InvalidResponse();
            if (!HasUniqueFields(input, end, file)) ambiguousIcons[index] = true;
        }
        if (input.Position != end) throw InvalidResponse();
    }

    // Protobuf 会用最后一次出现的值覆盖单值字段。遇到歧义时沿用原有文字解析，跳过该下标的图标。
    private static bool HasUniqueFields(CodedInputStream input, long dataEnd, bool file)
    {
        int size = input.ReadLength();
        long end = input.Position + size;
        if (size < 0 || end > dataEnd) throw InvalidResponse();
        int fields = 0, texts = 0, attributes = 0;
        uint attributeTag = file ? 34u : 8u; // File.icon 或 Label.format
        bool valid = true;
        while (input.Position < end)
        {
            var tag = ReadTag(input, ref fields);
            var number = WireFormat.GetTagFieldNumber(tag);
            if (number == 2) // File.package_name 或 Label.content
            {
                texts++;
                if (tag != 18) valid = false;
            }
            else if (number == WireFormat.GetTagFieldNumber(attributeTag))
            {
                attributes++;
                if (tag != attributeTag) valid = false;
            }
            input.SkipLastField();
        }
        if (input.Position != end) throw InvalidResponse();
        return valid && texts == 1 && attributes <= 1;
    }

    private static uint ReadTag(CodedInputStream input, ref int fields)
    {
        var tag = input.ReadTag();
        if (tag == 0 || ++fields > 256 ||
            WireFormat.GetTagWireType(tag) is WireFormat.WireType.StartGroup or WireFormat.WireType.EndGroup)
            throw InvalidResponse();
        return tag;
    }

    private static InvalidDataException InvalidResponse() => new("手机返回的最近应用数据无效。");
}
