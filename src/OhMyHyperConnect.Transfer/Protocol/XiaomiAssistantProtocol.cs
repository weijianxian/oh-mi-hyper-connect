using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiNotificationProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>Windows 公版 2.0.6.644 的 Continuity 接收路径。只识别来自当前手机的通知。</summary>
internal static partial class XiaomiAssistantProtocol
{
    internal const string Package = "com.aios.osbot";
    private static readonly MessageParser<NetworkingDeviceChange> ChangeParser =
        NetworkingDeviceChange.Parser.WithDiscardUnknownFields(true);

    // 本项目的独立收件地址。服务通告能建立局域网映射，手机另行核对 DeviceProfile 和转发规则。
    internal static string LocalId(string fullId) => "v1:4:pc_" + fullId[..32].ToLowerInvariant();

    internal static byte[] ServiceData(string localId)
    {
        var bytes = Encoding.UTF8.GetBytes(localId);
        if (bytes.Length is 0 or > 128) throw new ArgumentOutOfRangeException(nameof(localId));
        return [1, (byte)bytes.Length, .. bytes];
    }

    internal static string? PhoneId(NetworkDevice device, string peerFullId) =>
        MatchesPeer(device, peerFullId) ? ReadServices(device, out _) : null;

    private static bool MatchesPeer(NetworkDevice device, string peerFullId) =>
        (device.ShortId.Length == 0 || device.ShortId.Equals(peerFullId[..8], StringComparison.OrdinalIgnoreCase)) &&
        (device.FullId.IsEmpty || MatchesDevice(device.FullId.ToStringUtf8(), peerFullId));

    // HyperOS 4 的小爱将 com.aios.osbot.* 组件内置到了 com.miui.voiceassist。
    private static bool IsPhonePackage(string package) => package is Package or "com.miui.voiceassist";

    private static string? ReadServices(NetworkDevice device, out string result)
    {
        result = "none";
        string? phone = null;
        foreach (var service in device.Services)
        {
            if (!IsPhonePackage(service.App) ||
                service.Name != XiaomiMessageCenter.Assistant || service.HasStatus && service.Status != 1) continue;
            var id = ReadIdentity(service.Data.Span, out result);
            if (id == null) return null;
            if (phone != null && phone != id)
            {
                result = "conflict";
                return null;
            }
            phone = id;
        }
        return phone;
    }

    // SUID 的 0 是手机，1 是平板。不能套用 Lyra 的设备类型。
    [GeneratedRegex(@"\Av1:0:[A-Za-z0-9_:.~-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneAddress();

    private static string? ReadIdentity(ReadOnlySpan<byte> data, out string result)
    {
        // 手机尚未取得 SUID 时会发布单字节占位符。它不提供可用于验证通知来源的地址。
        if (data is [1])
        {
            result = "legacyPlaceholder";
            return null;
        }
        result = "malformedTlv";
        string? identity = null;
        int count = 0;
        while (!data.IsEmpty)
        {
            if (++count > 32 || data.Length < 2 || data[1] > data.Length - 2) return null;
            var value = data.Slice(2, data[1]);
            if (data[0] == 1)
            {
                if (identity != null || value.Length is 0 or > 128 || !Ascii.IsValid(value))
                {
                    result = "invalidSuid";
                    return null;
                }
                identity = Encoding.ASCII.GetString(value);
                if (!PhoneAddress().IsMatch(identity))
                {
                    result = "invalidSuid";
                    return null;
                }
            }
            data = data[(2 + value.Length)..];
        }
        result = identity == null ? "missingSuid" : "candidate";
        return identity;
    }

    // 只返回本地分类与计数。变更帧的设备信息可能是旧快照，下线帧也会携带完整服务列表。
    internal static string? DescribeAdvertisement(NetworkingEnvelope frame, string peerFullId, int peerType, string accountId)
    {
        NetworkDevice device;
        string source;
        bool offline = false;
        switch (frame)
        {
            case { Kind: 1, Sync: { Version: 1, Device: { } sync }, Reply: null, HasChange: false }:
                source = "kind=1";
                device = sync;
                break;
            case { Kind: 2, Reply: { Status: 0, Version: 1, Device: { } reply }, Sync: null, HasChange: false }:
                source = "kind=2";
                device = reply;
                break;
            case { Kind: 3, HasChange: true, Sync: null, Reply: null }:
                if (frame.Change.Length is 0 or > 65535) return null;
                NetworkingDeviceChange change;
                try { change = ChangeParser.ParseFrom(frame.Change); }
                catch (InvalidProtocolBufferException) { return "kind=3 malformed"; }
                if (!change.HasChangeType || change.ChangeType is 4 or > 255 || change.HasScreen) return null;
                if (!change.DeviceId.IsEmpty && !Ascii.EqualsIgnoreCase(change.DeviceId.Span, peerFullId) &&
                    !Ascii.EqualsIgnoreCase(change.DeviceId.Span, peerFullId.AsSpan(0, 8))) return "kind=3 peer=mismatch";
                if (change.Device == null) return null;
                offline = change.ChangeType == 7;
                source = $"kind=3 change={change.ChangeType}";
                device = change.Device;
                break;
            default:
                return null;
        }

        if (device.ShortId.Length == 0 && device.FullId.IsEmpty) return $"{source} peer=missing";
        if (!MatchesPeer(device, peerFullId) || device.HasDeviceType && device.DeviceType != (ulong)peerType ||
            !device.AccountId.IsEmpty && !Ascii.EqualsIgnoreCase(device.AccountId.Span, accountId))
            return $"{source} peer=mismatch";
        if (offline) return $"{source} offline";

        int named = 0, known = 0, active = 0, implicitStatus = 0, maxBytes = 0;
        foreach (var service in device.Services)
        {
            if (service.Name != XiaomiMessageCenter.Assistant) continue;
            named++;
            if (!IsPhonePackage(service.App)) continue;
            known++;
            if (!service.HasStatus) implicitStatus++;
            else if (service.Status == 1) active++;
            maxBytes = Math.Max(maxBytes, service.Data.Length);
        }
        var version = device switch
        {
            { HasServiceVersion: false } => "missing",
            { ServiceVersion: 0 } => "zero",
            { ServiceVersion: > uint.MaxValue } => "invalid",
            _ => "present"
        };
        ReadServices(device, out var result);
        return $"{source} version={version} named={named} known={known} active={active} " +
            $"implicit={implicitStatus} maxBytes={maxBytes} address={result}";
    }

    internal static PhoneNotification? ReadForward(JsonElement packet, string phone, string peerShort, string local,
        IReadOnlyList<string> requested, out bool permissionHint) =>
        ReadForward(packet, phone, peerShort, local, requested, out permissionHint, null);

    internal static PhoneNotification? ReadForward(JsonElement packet, string phone, string peerShort, string local,
        IReadOnlyList<string> requested, out bool permissionHint, XiaomiNotificationIdentityMap? identities)
    {
        permissionHint = false;
        if (Text(packet, "linkType") != "a2a-task" || Text(packet, "fromDevice") != phone) return null;
        if (Field(packet, "fromContinuityDevice").ValueKind != JsonValueKind.Undefined &&
            !string.Equals(Text(packet, "fromContinuityDevice"), peerShort, StringComparison.OrdinalIgnoreCase)) return null;
        var targets = Field(packet, "toDevices");
        if (targets.ValueKind != JsonValueKind.Array || !targets.EnumerateArray().Any(
                target => target.ValueKind == JsonValueKind.String && target.ValueEquals(local))) return null;

        var envelope = Field(packet, "envelope");
        using var nested = envelope.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(envelope.GetString()!, JsonOptions) : null;
        if (nested != null) envelope = nested.RootElement;
        if (Text(envelope, "jsonrpc") != "2.0" || Text(envelope, "method") != "rpc/call") return null;
        var parameters = Field(envelope, "params");
        var method = Text(parameters, "rpccallMethod");
        var args = Field(parameters, "rpccallParams");
        // 身份只来自这条连接已经确认的服务映射，不能由正文改写。
        if (Text(args, "sourceDeviceId") != phone ||
            Field(args, "targetDeviceId").ValueKind != JsonValueKind.Undefined && Text(args, "targetDeviceId") != local)
            return null;
        permissionHint = method == "notif.forward.permissionHint";
        if (method != "notif.forward") return null;

        var message = Field(args, "notification");
        var package = Text(message, "packageName");
        if (package == null || !requested.Contains(package, StringComparer.Ordinal)) return null;
        var notificationKey = Text(message, "notificationKey");
        var identity = notificationKey ?? Text(args, "forwardId") ?? Text(packet, "mid");
        var number = Number(message, "notificationId")?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (number != null)
        {
            var tag = Text(message, "notificationTag");
            identity = string.IsNullOrEmpty(tag) ? number : $"{tag}|{number}";
        }
        if (string.IsNullOrWhiteSpace(identity)) return null;
        if (identities != null && !CanCorrelate(message, number, assistant: true)) identities = null;
        return Create(package, identity, Text(message, "title") ?? "", Text(message, "content") ?? "",
            identities, notificationKey, number, assistant: true);
    }
}
