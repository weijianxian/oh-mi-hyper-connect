using System.Text.Json;
using Hyperclix.Proto.Lyra;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiNotificationProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

// 线路名、信任等级和回调参数参考 xiaomi-interconnect da220f1 的 notify_trans/rpc_handler.rs。
// 独立通道只为本次已获准的 MiLink 订阅收件。协商和逐应用确认仍由 MessageCenter 负责。
internal static class XiaomiNotificationRpc
{
    internal const int MaxPayload = 64 * 1024;

    private static (string App, string Name)? Service(string service) => service switch
    {
        "com.milink.service:NotificationTrans" or "NotificationTrans" => ("com.milink.service", "NotificationTrans"),
        "com.milink.service:notifi_trans" or XiaomiMessageCenter.Notifications =>
            ("com.milink.service", XiaomiMessageCenter.Notifications),
        "pcmanager:NotificationTrans" => ("pcmanager", "NotificationTrans"),
        _ => null
    };

    internal static bool IsService(string service) => Service(service) != null;

    internal static bool IsAdvertisedLocally(NetworkDevice device, string service) =>
        Service(service) is { } required && device.Services.Any(item =>
            item.App == required.App && item.Name == required.Name && item.Status == 1 &&
            item.Data.Span is [0x35, 1, 1, 3]);

    internal static bool IsAdvertisedByPhone(NetworkDevice device)
    {
        var found = false;
        foreach (var service in device.Services)
        {
            if (service.App != "com.milink.service" ||
                service.Name is not ("NotificationTrans" or XiaomiMessageCenter.Notifications)) continue;
            if (service.HasStatus && service.Status != 1 ||
                !service.Data.IsEmpty && service.Data.Span is not [0x35, 1, 1, 3]) return false;
            found = true;
        }
        return found;
    }

    internal static bool IsTimeoutSupported(ulong milliseconds) => milliseconds is 10_000 or 15_000 or 20_000 or 30_000;

    internal static bool IsUnsubscribe(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload, JsonOptions);
        var root = document.RootElement;
        return Text(root, "className") == "noti_trans" && Text(root, "methodName") == "un_sub";
    }

    internal readonly record struct Message(
        XiaomiNotifications.Packet? Packet, bool Revoked, long? RequestId = null);

    internal static Message? Read(ReadOnlyMemory<byte> payload, bool hasUnsubscribe)
    {
        if (payload.Length is 0 or > MaxPayload) return null;
        try
        {
            using var document = JsonDocument.Parse(payload, JsonOptions);
            var root = document.RootElement;
            if (Field(root, "jsonrpc").ValueKind != JsonValueKind.Undefined ||
                Field(root, "method").ValueKind != JsonValueKind.Undefined)
                return ReadCallback(root);

            var data = Field(root, "data");
            switch (Text(root, "className"), Text(root, "methodName"))
            {
                case ("noti_post", "trans" or "handle"):
                case ("noti_trans", "handle"):
                    if (Field(data, "message").ValueKind != JsonValueKind.Object) return null;
                    return new Message(new XiaomiNotifications.Packet(payload.ToArray()) { IsRpc = true }, false);
                case ("un_sub_callback", "result") when hasUnsubscribe && Number(data, "code") is -1 or -2:
                case ("sub_callback" or "query_callback", "result") when Number(data, "code") is -1 or -2:
                    return new Message(new XiaomiNotifications.Packet(payload.ToArray()) { IsRpc = true }, true);
                default:
                    return null;
            }
        }
        catch (JsonException) { return null; }
    }

    private static Message? ReadCallback(JsonElement root)
    {
        if (Text(root, "method") is not { } method) return null;

        long? requestId = null;
        var id = Field(root, "id");
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value)) requestId = value;

        // 与参考实现一致：方法名只要求包含 subscribecallback 且以 .onResult 结尾。
        if (!method.Contains("subscribecallback", StringComparison.OrdinalIgnoreCase) ||
            !method.EndsWith(".onresult", StringComparison.OrdinalIgnoreCase))
            return requestId is null ? null : new Message(null, false, requestId);

        if (!TryReadSubscriptionCode(Field(root, "params"), out var code) || code is not (-1 or -2))
            return requestId is null ? null : new Message(null, false, requestId);

        // 只投递关闭开关和撤权。成功、缺密钥或其他错误均不能改变原订阅或发起新申请。
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            className = "sub_callback", methodName = "result", data = new { code }
        });
        return new Message(new XiaomiNotifications.Packet(bytes) { IsRpc = true }, true, requestId);
    }

    private static bool TryReadSubscriptionCode(JsonElement parameters, out int code)
    {
        code = 0;
        if (parameters.ValueKind == JsonValueKind.Array)
        {
            if (parameters.GetArrayLength() >= 2 &&
                parameters[0].ValueKind == JsonValueKind.Number && parameters[0].TryGetInt32(out code))
                return true;
            if (parameters.GetArrayLength() == 0) return false;
            parameters = parameters[0];
        }
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("result", out _)) return false;
        if (Number(parameters, "code") is not { } value) return false;
        code = value;
        return true;
    }

    internal static byte[] Reply(long id) =>
        JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result = (object?)null });
}
