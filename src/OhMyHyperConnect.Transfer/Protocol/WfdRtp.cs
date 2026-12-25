// 参考 HyperClix 37d8b46 (MIT) crates/hyperclix-media/src/wfd/handlers.rs。
// Copyright (c) 2026 linglitel，许可见 LICENSE.hyperclix.txt。增加端口绑定、去重和逐包 TS 校验。
using System.Buffers.Binary;
using System.Net;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class WfdRtp
{
    private const int TsPacketSize = 188;
    private const int RecoveryIntervalMs = 600;
    private readonly IPAddress _peerIp;
    private int? _rtpPort;
    private int? _rtcpPort;
    private uint? _source;
    private ushort _nextSequence;
    private long? _lastRecovery;

    internal IPEndPoint? RtpEndpoint => _rtpPort is int port ? new(_peerIp, port) : null;
    internal IPEndPoint? RtcpEndpoint => _rtcpPort is int port ? new(_peerIp, port) : null;
    internal bool ReceivedMedia => _source.HasValue;
    internal bool ReceivedFromPeer { get; private set; }
    internal bool ReceivedOnExpectedPort { get; private set; }

    internal WfdRtp(IPAddress peerIp, string? transport)
    {
        _peerIp = peerIp;
        if (transport is null) return;

        var fields = transport.Split(';', StringSplitOptions.TrimEntries);
        if (!fields[0].Equals("RTP/AVP/UDP", StringComparison.OrdinalIgnoreCase) &&
            !fields[0].Equals("RTP/AVP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("投屏设备未选择 UDP 传输。");
        foreach (var field in fields.Skip(1))
        {
            var pair = field.Split('=', 2, StringSplitOptions.TrimEntries);
            if (!pair[0].Equals("server_port", StringComparison.OrdinalIgnoreCase)) continue;
            if (pair.Length != 2 || _rtpPort.HasValue)
                throw new InvalidDataException("投屏设备的媒体端口无效。");
            var ports = pair[1].Split('-', 2);
            _rtpPort = ParsePort(ports[0]);
            if (ports.Length == 2) _rtcpPort = ParsePort(ports[1]);
        }
    }

    private static int ParsePort(string value)
    {
        if (!ushort.TryParse(value, out var port) || port == 0)
            throw new InvalidDataException("投屏设备的媒体端口无效。");
        return port;
    }

    internal bool TryRead(IPEndPoint sender, ReadOnlyMemory<byte> packet, long nowMs,
        out ReadOnlyMemory<byte> payload, out bool requestIdr)
    {
        payload = default;
        requestIdr = false;
        if (!sender.Address.Equals(_peerIp)) return false;
        ReceivedFromPeer = true;
        if (_rtpPort.HasValue && sender.Port != _rtpPort) return false;
        ReceivedOnExpectedPort = true;

        var bytes = packet.Span;
        if (bytes.Length < 12 || bytes[0] >> 6 != 2) return false;
        var type = bytes[1] & 0x7f;
        if (type != 33 && type < 96) return false;

        // RFC 3550 的 CSRC 和扩展长度均以 32 位字为单位，填充长度包含末字节。
        var offset = 12 + (bytes[0] & 0x0f) * 4;
        if ((bytes[0] & 0x10) != 0)
        {
            if (offset + 4 > bytes.Length) return false;
            offset += 4 + BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 2)..]) * 4;
        }
        var end = bytes.Length;
        if ((bytes[0] & 0x20) != 0)
        {
            if (bytes[^1] == 0) return false;
            end -= bytes[^1];
        }
        if (end <= offset || (end - offset) % TsPacketSize != 0) return false;
        for (var i = offset; i < end; i += TsPacketSize)
            if (bytes[i] != 0x47) return false;

        var source = BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]);
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        if (_source == source)
        {
            // 按 16 位序号环计算，迟到和重复包不能回退已交付的 TS。
            var gap = unchecked((ushort)(sequence - _nextSequence));
            if (gap >= 0x8000) return false;
            if (gap != 0 && (_lastRecovery is not long last || nowMs - last >= RecoveryIntervalMs))
            {
                requestIdr = true;
                _lastRecovery = nowMs;
            }
        }
        _source = source;
        _nextSequence = unchecked((ushort)(sequence + 1));
        // 部分设备省略 server_port，只从通过校验的首包学习端口。
        _rtpPort ??= sender.Port;
        payload = packet[offset..end];
        return true;
    }

    internal bool AcceptSenderReport(IPEndPoint sender, ReadOnlySpan<byte> packet)
    {
        if (!sender.Address.Equals(_peerIp) || (_rtcpPort.HasValue && sender.Port != _rtcpPort))
            return false;
        if (packet.Length < 28 || packet[0] >> 6 != 2 || packet[1] != 200) return false;
        var length = (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) + 1) * 4;
        var reportCount = packet[0] & 0x1f;
        if (length < 28 + 24 * reportCount || length > packet.Length) return false;
        _rtcpPort ??= sender.Port;
        return true;
    }
}
