using System.Diagnostics;
using System.Globalization;
using System.Text;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private sealed record StatusFields(string? Model, bool? ScreenOn, long ScreenAt);

    private static readonly MessageParser<DeviceStatusFrame> StatusParser =
        DeviceStatusFrame.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<StatusChange> ChangeParser =
        StatusChange.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<LegacyStatusChange> LegacyChangeParser =
        LegacyStatusChange.Parser.WithDiscardUnknownFields(true);
    private static readonly UTF8Encoding StatusUtf8 = new(false, true);
    private volatile StatusFields _statusFields = new(null, null, 0);

    internal event Action? DeviceStatusChanged;

    internal bool MatchesStatusDevice(TransferDevice device) =>
        !_lifecycle.IsCancellationRequested && _networking?.Auth?.Complete == true &&
        _account.DeviceType == XiaomiLyraAccount.DeviceTypeFor(_publishReceive) &&
        PeerFullId != _account.FullId && device.Id == $"{_endpoint}/{PeerFullId}" &&
        (device.StableId == PeerFullId || device.StableId == device.Id);

    internal (DeviceStatus Status, long ScreenAt) ReadDeviceStatus()
    {
        var fields = _statusFields;
        // 类型在证书验证时核对，地址取自实际 KCP 连接。能力掩码不能判定手机正在使用 Wi-Fi。
        return (new DeviceStatus(StatusDeviceType(_peerType), fields.Model, fields.ScreenOn,
            "局域网", _endpoint.Address.ToString()), fields.ScreenAt);
    }

    // 仅由主连接的单一读取循环在 Networking 解密并确认模块为 0 后调用。
    private void UpdateDeviceStatus(ReadOnlySpan<byte> body)
    {
        if (body.Length is 0 or > 65535 || _networking?.Auth?.Complete != true ||
            _lifecycle.IsCancellationRequested || PeerFullId == _account.FullId) return;
        try
        {
            var frame = StatusParser.ParseFrom(body);
            switch (frame)
            {
                case { Kind: 1, Sync: { Kind: 1, Device: { } request }, Reply: null, HasChange: false }:
                    if (MatchesStatusInfo(request)) ApplyStatusDevice(request);
                    break;
                case { Kind: 2, Reply: { Result: 0, Kind: 1, Device: { } reply }, Sync: null, HasChange: false }:
                    if (MatchesStatusInfo(reply)) ApplyStatusDevice(reply);
                    break;
                case { Kind: 3, HasChange: true, Sync: null, Reply: null }:
                    ApplyStatusChange(frame.Change);
                    break;
            }
        }
        catch (InvalidProtocolBufferException)
        {
            // 未识别的可选状态字段不能中止同一连接上的其他业务。
        }
    }

    private bool MatchesStatusId(ByteString id) =>
        Ascii.EqualsIgnoreCase(id.Span, PeerFullId) || Ascii.EqualsIgnoreCase(id.Span, _peerShort);

    private bool MatchesStatusInfo(StatusDevice info) =>
        (!info.DeviceId.IsEmpty || !info.ShortId.IsEmpty) &&
        (info.DeviceId.IsEmpty || MatchesStatusId(info.DeviceId)) &&
        (info.ShortId.IsEmpty || Ascii.EqualsIgnoreCase(info.ShortId.Span, _peerShort)) &&
        (!info.HasDeviceType || info.DeviceType == (ulong)_peerType);

    private void ApplyStatusDevice(StatusDevice info)
    {
        var market = StatusName(info.MarketName);
        var model = StatusName(info.ModelName);
        var label = market != null && model != null && !market.Equals(model, StringComparison.OrdinalIgnoreCase)
            ? $"{market}（{model}）" : market ?? model;
        var previous = _statusFields;
        _statusFields = new(label ?? previous.Model,
            info.HasScreenState ? ScreenOn(info.ScreenState) : previous.ScreenOn,
            info.HasScreenState ? Stopwatch.GetTimestamp() : previous.ScreenAt);
        if (previous.ScreenOn != _statusFields.ScreenOn)
            MediaTrace.Log.Packet($"Peer screenOn={_statusFields.ScreenOn} receive={_publishReceive}");
        DeviceStatusChanged?.Invoke();
    }

    private void ApplyStatusChange(ByteString payload)
    {
        var change = ChangeParser.ParseFrom(payload);
        if (!change.DeviceId.IsEmpty && !MatchesStatusId(change.DeviceId)) return;
        if (change.Device != null && !MatchesStatusInfo(change.Device)) return;
        bool? screenOn;
        if (change.ChangeType == 4 && change.Screen is { } screen)
        {
            screenOn = ScreenOn(screen.State);
        }
        else if (!change.HasChangeType && change.Device == null && change.Screen == null &&
                 LegacyChangeParser.ParseFrom(payload).Screen is { } legacy)
        {
            screenOn = legacy.IsScreenOn switch { 0 => false, 1 => true, _ => null };
        }
        else
        {
            // 类型 7 携带的设备信息用于下线，不能当成新的在线快照。
            if (change.HasChangeType && change.ChangeType != 7 && change.Device is { } device)
                ApplyStatusDevice(device);
            return;
        }
        if (_statusFields.ScreenOn != screenOn)
            MediaTrace.Log.Packet($"Peer screenOn={screenOn} receive={_publishReceive}");
        _statusFields = new(_statusFields.Model, screenOn, Stopwatch.GetTimestamp());
        DeviceStatusChanged?.Invoke();
    }

    // NetBus ScreenState 的 ON 和 UNLOCK 均表示亮屏。仅向界面公开亮灭状态。
    private static bool? ScreenOn(ulong state) => state switch { 1 or 3 => true, 2 => false, _ => null };

    private static string? StatusName(ByteString bytes)
    {
        if (bytes.Length is 0 or > 512) return null;
        string value;
        try { value = StatusUtf8.GetString(bytes.Span).Trim(); }
        catch (DecoderFallbackException) { return null; }
        if (value.Length is 0 or > 128 || value.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator)) return null;
        return value;
    }

    // Lyra 类型编号参照 xiaomi-interconnect da220f1 的 device_type.rs。
    private static string? StatusDeviceType(int type) => type switch
    {
        1 or 11 => "手机",
        2 or 12 => "平板",
        3 => "电视",
        4 or (>= 13 and <= 17) or 21 => "电脑",
        5 or 7 => "音箱",
        6 => "穿戴设备",
        8 => "汽车",
        9 => "路由器",
        10 => "摄像头",
        18 => "眼镜",
        19 => "手表",
        20 => "网络存储",
        _ => null
    };
}
