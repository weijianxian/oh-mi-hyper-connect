using System.Globalization;
using System.Text.Unicode;
using Google.Protobuf;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>读取已去掉五字节 CAST 帧头的 type 10 通知正文。</summary>
internal static class XiaomiCastNotification
{
    internal const int MaxPayload = 1024 * 1024;
    private const int MaxFields = 256;
    private const int MaxDepth = 8;
    private const int MaxTextBytes = 64 * 1024;
    private static readonly MessageParser<ProtoNotification> Parser =
        ProtoNotification.Parser.WithDiscardUnknownFields(true);

    internal static PhoneNotification? Read(byte[] data, IReadOnlyList<string> packages) =>
        Read(data, packages, null);

    internal static PhoneNotification? Read(byte[] data, IReadOnlyList<string> packages,
        XiaomiNotificationIdentityMap? identities)
    {
        if (data.Length is 0 or > MaxPayload || !NotificationApps.IsValid(packages)) return null;

        ProtoNotification notification;
        try
        {
            if (!HasValidShape(data)) return null;
            using var stream = new MemoryStream(data, writable: false);
            using var input = CodedInputStream.CreateWithLimits(stream, MaxPayload, MaxDepth);
            notification = Parser.ParseFrom(input);
        }
        catch (InvalidProtocolBufferException) { return null; }

        var separator = notification.Id.IndexOf('~');
        if (separator is < 1 or > NotificationApps.MaximumLength) return null;
        var package = notification.Id[..separator];
        if (!packages.Contains(package, StringComparer.Ordinal)) return null;

        // Android 拼接的是有符号 Int32 的十进制表示，负号也是通知标识的一部分。
        var identity = notification.Id.AsSpan(separator + 1);
        if (identity.Length is 0 or > 11 ||
            !int.TryParse(identity, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
            return null;
        var number = id.ToString(CultureInfo.InvariantCulture);
        if (!identity.SequenceEqual(number)) return null;

        if (!IsText(notification.Title) || !IsText(notification.Text) || !IsText(notification.BigText) ||
            !notification.Lines.All(IsText) || !notification.Messages.All(message => IsText(message.Text)) ||
            notification.Lines.Sum(line => line.Length + 1) > MaxTextBytes + 1)
            return null;
        return XiaomiNotificationProtocol.Create(package, number, notification.Title.ToStringUtf8(), Body(notification),
            identities, null, number);
    }

    // 生成的解析器会覆盖重复的 id，并为每个空子消息分配对象。先检查标识唯一性和字段总数。
    private static bool HasValidShape(byte[] data)
    {
        using var input = new CodedInputStream(data);
        int count = 0;
        bool hasId = false;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var wireType = WireFormat.GetTagWireType(tag);
            if (++count > MaxFields || wireType is WireFormat.WireType.StartGroup or WireFormat.WireType.EndGroup)
                return false;
            var field = WireFormat.GetTagFieldNumber(tag);
            // 本地声明的通知字段均为长度前缀格式。未知字段按原始线类型跳过。
            if (wireType != WireFormat.WireType.LengthDelimited && ProtoNotification.Descriptor.FindFieldByNumber(field) != null)
                return false;
            if (field == ProtoNotification.IdFieldNumber)
            {
                if (hasId) return false;
                hasId = true;
            }
            input.SkipLastField();
        }
        return hasId;
    }

    private static bool IsText(ByteString value) =>
        value.Length <= MaxTextBytes && !value.Span.Contains((byte)0) && Utf8.IsValid(value.Span);

    private static string Body(ProtoNotification notification)
    {
        var text = notification.Text.ToStringUtf8();
        if (!string.IsNullOrWhiteSpace(text)) return text;
        var expanded = notification.BigText.ToStringUtf8();
        if (!string.IsNullOrWhiteSpace(expanded)) return expanded;
        var lines = notification.Lines.Select(line => line.ToStringUtf8())
            .Where(line => !string.IsNullOrWhiteSpace(line));
        var summary = string.Join('\n', lines);
        if (summary.Length > 0) return summary;
        return notification.Messages.Select(message => message.Text.ToStringUtf8())
            .LastOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }
}
