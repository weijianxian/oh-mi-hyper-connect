using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>MiLink 18.2.3.0 的 notifi_trans 业务消息。字段及样本见 docs/notification-protocol.md。</summary>
internal static class XiaomiNotificationProtocol
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 16, AllowDuplicateProperties = false };

    internal static byte[] Exchange() => """{"className":"noti_trans","methodName":"exc_key"}"""u8.ToArray();
    internal static byte[] Query() => """{"className":"noti_trans","methodName":"query"}"""u8.ToArray();

    internal static byte[] Acknowledge(int number) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        className = "noti_trans", methodName = "ack_key", data = new { enc_number = number }
    });

    internal static byte[] Subscription(IReadOnlyList<string> packages, bool enable)
    {
        if (!NotificationApps.IsValid(packages)) throw new ArgumentException("请选择有效应用。", nameof(packages));
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            className = "noti_trans",
            methodName = enable ? "sub" : "un_sub",
            data = new { app_list = packages.Select(packageName => new { packageName, firstInstallTime = 0 }) }
        });
    }

    internal static JsonElement Field(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value) ? value : default;

    internal static string? Text(JsonElement parent, string key) => ReadString(Field(parent, key));

    private static string? ReadString(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.String) return null;
        // JsonDocument 延迟解码字符串，非法 UTF-8 或不成对的代理项会在此处抛错。
        try { return field.GetString(); }
        catch (InvalidOperationException error) { throw new JsonException("通知文字编码无效。", error); }
    }

    internal static int? Number(JsonElement parent, string key)
    {
        var field = Field(parent, key);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number) ? number : null;
    }

    internal static long? Timestamp(JsonElement message)
    {
        var value = Field(message, "timestamp");
        if (!(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var time)) &&
            !long.TryParse(ReadString(value), System.Globalization.CultureInfo.InvariantCulture, out time)) return null;
        // 同一条消息在不同入口的时间单位可能不同。只归一化可辨认的 Unix 时间戳。
        return time switch
        {
            >= 1_500_000_000 and <= 4_102_444_800 => time * 1_000,
            >= 1_500_000_000_000_000 and <= 4_102_444_800_000_000 => time / 1_000,
            >= 1_500_000_000_000_000_000 and <= 4_102_444_800_000_000_000 => time / 1_000_000,
            _ => time
        };
    }

    internal static AesGcm? ReadKey(JsonElement result)
    {
        if (Text(result, "encryptionKey") is not { } encoded) return null;
        Span<byte> key = stackalloc byte[32];
        try
        {
            var value = encoded.AsSpan().Trim();
            if (value.Length == 64)
            {
                if (Convert.FromHexString(value, key, out _, out var written) != OperationStatus.Done || written != 32)
                    return null;
            }
            else if (!Convert.TryFromBase64Chars(value, key, out var written) || written != 32) return null;
            return new AesGcm(key, 16);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static string[] Accepted(JsonElement data, IReadOnlyList<string> requested) =>
        Accepted(data, requested, out _);

    internal static string[] Accepted(JsonElement data, IReadOnlyList<string> requested, out string[] rejected) =>
        Accepted(data, requested, out rejected, out _);

    internal static string[] Accepted(JsonElement data, IReadOnlyList<string> requested, out string[] rejected,
        out string[] notInstalled)
    {
        rejected = [];
        notInstalled = [];
        var results = Field(data, "result");
        if (Number(data, "code") != 1 || results.ValueKind != JsonValueKind.Array) return [];
        var decisions = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var item in results.EnumerateArray())
        {
            var package = Text(Field(item, "appInfo"), "packageName");
            if (package is null || !requested.Contains(package, StringComparer.Ordinal)) continue;
            // 同一包名只采信唯一一项。重复或无效的结果既不授权，也不能确定未安装。
            if (!decisions.TryAdd(package, Number(item, "resultCode"))) decisions[package] = null;
        }
        // 区分明确拒绝和未提及的包名。后者可能属于另一批请求。
        rejected = decisions.Where(item => item.Value != 1).Select(item => item.Key).ToArray();
        notInstalled = requested.Where(package => decisions.GetValueOrDefault(package) == -20001).ToArray();
        return requested.Where(package => decisions.GetValueOrDefault(package) == 1).ToArray();
    }

    internal static PhoneNotification? ReadPost(JsonElement message, AesGcm key, IReadOnlySet<string> accepted,
        string peerFullId, string localFullId) =>
        ReadPost(message, key, accepted, peerFullId, localFullId, null);

    internal static PhoneNotification? ReadPost(JsonElement message, AesGcm key, IReadOnlySet<string> accepted,
        string peerFullId, string localFullId, XiaomiNotificationIdentityMap? identities)
    {
        var package = Text(message, "packageName");
        if (package is null || !accepted.Contains(package) ||
            !MatchesDevice(message, "senderDeviceId", peerFullId) ||
            !MatchesDevice(message, "targetDeviceId", localFullId)) return null;
        // Android 媒体播放控制会频繁更新进度，不投递为消息通知。
        if (string.Equals(Text(message, "category")?.Trim(), "transport", StringComparison.OrdinalIgnoreCase))
            return null;

        var notificationKey = Text(message, "notificationKey");
        var number = Number(message, "notificationId")?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var identity = string.IsNullOrWhiteSpace(notificationKey) ? number : notificationKey;
        if (identity == null) return null;
        var title = ReadDisplayField(message, "title", key);
        var content = ReadDisplayField(message, "content", key);
        if (title is null || content is null) return null;
        if (identities != null && !CanCorrelate(message, number, assistant: false)) identities = null;
        return Create(package, identity, title, content, identities, notificationKey, number);
    }

    // 可选字段类型异常时仍按各通道原规则展示，不能把异常值当成缺省值参与关联。
    internal static bool CanCorrelate(JsonElement message, string? number, bool assistant)
    {
        if (number == null && Field(message, "notificationId").ValueKind is not
            (JsonValueKind.Null or JsonValueKind.Undefined)) return false;
        if (Field(message, "notificationKey").ValueKind is not
            (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined)) return false;
        // 目前仅小爱证实了 notificationTag 与 notificationId 的组合语义。
        return Field(message, "notificationTag").ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => true,
            JsonValueKind.String => assistant && number != null,
            _ => false
        };
    }

    internal static PhoneNotification? Create(string package, string identity, string title, string content) =>
        Create(package, identity, title, content, null, null, null);

    internal static PhoneNotification? Create(string package, string identity, string title, string content,
        XiaomiNotificationIdentityMap? identities, string? notificationKey, string? number, bool assistant = false)
    {
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(content)) return null;
        // 关联时使用完整摘要，交付时沿用原来的 16 位十六进制标识。
        string Digest(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{package}|{value}")));

        var original = Digest(identity);
        var tag = original;
        // forwardId 和 mid 只是小爱的回退标识，不能据此建立 Android 通知的关联。
        if (identities != null && (number != null || !string.IsNullOrWhiteSpace(notificationKey)))
        {
            string? Alias(string? value) => string.IsNullOrWhiteSpace(value) ? null :
                value == identity ? original : Digest(value);
            var evidence = new XiaomiNotificationIdentity(original, Alias(notificationKey), Alias(number),
                assistant && number != null ? original : null);
            tag = identities.Resolve(package, evidence);
        }
        return new PhoneNotification(package, tag[..16], title, content);
    }

    private static bool MatchesDevice(JsonElement message, string name, string fullId)
    {
        var field = Field(message, name);
        if (field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        return ReadString(field) is { } id && MatchesDevice(id, fullId);
    }

    internal static bool MatchesDevice(string id, string fullId) =>
        id.Length switch
        {
            0 => true,
            8 => fullId.StartsWith(id, StringComparison.OrdinalIgnoreCase),
            64 => fullId.Equals(id, StringComparison.OrdinalIgnoreCase),
            43 => Base64Url.EncodeToString(Convert.FromHexString(fullId)) == id,
            _ => false
        };

    private static string? ReadDisplayField(JsonElement message, string name, AesGcm key)
    {
        var field = Field(message, name);
        if (field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        if (ReadString(field) is not { } text) return null;
        // 明文与密文可以逐字段混用。完整封套认证失败时不可回退展示原始密文。
        if (text.Length < 40) return text;
        var buffer = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, buffer, out var size) || size < 28) return text;
        var packet = buffer.AsSpan(0, size);
        var plain = new byte[size - 28];
        try
        {
            key.Decrypt(packet[..12], packet[12..^16], packet[^16..], plain);
            return Utf8.GetString(plain);
        }
        catch (CryptographicException) { return null; }
        catch (DecoderFallbackException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
