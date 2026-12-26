// 参考 HyperClix 37d8b46 (MIT) crates/hyperclix-media/src/wfd/handlers.rs。
// Copyright (c) 2026 linglitel，许可见 LICENSE.hyperclix.txt。增加端口绑定、去重和逐包 TS 校验。
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class WfdRtp
{
    private const int TsPacketSize = 188;
    private const int RecoveryIntervalMs = 600;
    private readonly IPAddress _peerIp;
    private readonly uint? _setupSsrc;
    private readonly bool _invalidSetupSsrc;
    private uint? _reportSsrc;
    private int? _rtpSourcePort;
    private int? _rtcpSourcePort;
    private PortCandidate? _candidate;
    private uint? _source;
    private ushort _nextSequence;
    private long _nextRecovery;
    private long _feedbackAfter;

    // RFC 2326 §12.39 的 server_port 是手机接收端口。探测目标与实际入站源端口分别保存。
    internal IPEndPoint? RtpEndpoint { get; }
    internal IPEndPoint? RtcpEndpoint { get; }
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
            if (pair[0].Equals("ssrc", StringComparison.OrdinalIgnoreCase))
            {
                // 有歧义时仍兼容原端口，但禁止学习其他端口。
                if (_setupSsrc.HasValue || pair.Length != 2 || pair[1].Length != 8 ||
                    !uint.TryParse(pair[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var ssrc))
                    _invalidSetupSsrc = true;
                else
                    _setupSsrc = ssrc;
                continue;
            }
            if (!pair[0].Equals("server_port", StringComparison.OrdinalIgnoreCase)) continue;
            if (pair.Length != 2 || RtpEndpoint != null)
                throw new InvalidDataException("投屏设备的媒体端口无效。");
            var ports = pair[1].Split('-', 2);
            RtpEndpoint = new IPEndPoint(peerIp, ParsePort(ports[0]));
            if (ports.Length == 2) RtcpEndpoint = new IPEndPoint(peerIp, ParsePort(ports[1]));
        }
        _rtcpSourcePort = RtcpEndpoint?.Port;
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
        if (!sender.Address.Equals(_peerIp) || sender.Port == 0) return false;
        ReceivedFromPeer = true;
        if (_rtpSourcePort.HasValue && sender.Port != _rtpSourcePort) return false;
        var remapped = RtpEndpoint != null && sender.Port != RtpEndpoint.Port;
        if (!remapped) ReceivedOnExpectedPort = true;
        if (!TryGetTransportStream(packet, out var ts)) return false;

        var bytes = packet.Span;
        var source = BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]);
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        if (remapped && _source.HasValue && source != _source) return false;
        if (remapped && !ReceivedMedia)
        {
            // 手机 VPN 转发 UDP 时可能重写源端口。仅在首包阶段验证同一手机的候选流。
            if (sender.Port == _rtcpSourcePort || _invalidSetupSsrc ||
                (_setupSsrc.HasValue && source != _setupSsrc) ||
                (_reportSsrc.HasValue && source != _reportSsrc)) return false;
            _candidate ??= new PortCandidate();
            if (!_candidate.Observe(sender.Port, source, bytes[1] & 0x7f, sequence, nowMs, ts.Span))
                return false;
            ts = _candidate.Payload;
        }
        if (_source == source)
        {
            // 按 16 位序号环计算，迟到和重复包不能回退已交付的 TS。
            var gap = unchecked((ushort)(sequence - _nextSequence));
            if (gap >= 0x8000) return false;
            if (gap != 0) requestIdr = TryRequestRecovery(nowMs);
        }
        // 未声明 server_port 时仍由第一个有效包确定端口。交付后本次会话不再换端口。
        _rtpSourcePort = sender.Port;
        _candidate = null;
        _source = source;
        _nextSequence = unchecked((ushort)(sequence + 1));
        payload = ts;
        return true;
    }

    // PLAY 和首包探测已经请求过 IDR。给在途关键帧留出时间，实际 RTP 跳号仍可立即处理。
    internal void DeferFeedback(long nowMs) => _feedbackAfter = nowMs + RecoveryIntervalMs;

    internal bool TryRequestFeedback(long nowMs, out int delayMs)
    {
        delayMs = (int)Math.Max(0, Math.Max(_feedbackAfter, _nextRecovery) - nowMs);
        return delayMs == 0 && TryRequestRecovery(nowMs);
    }

    // 同一路视频的 RTP 缺包、解复用和播放器丢帧共用恢复间隔。
    internal bool TryRequestRecovery(long nowMs)
    {
        if (nowMs < _nextRecovery) return false;
        _nextRecovery = nowMs + RecoveryIntervalMs;
        return true;
    }

    private static bool TryGetTransportStream(ReadOnlyMemory<byte> packet, out ReadOnlyMemory<byte> payload)
    {
        payload = default;
        var bytes = packet.Span;
        if (bytes.Length is < 12 or > ushort.MaxValue || bytes[0] >> 6 != 2) return false;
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
        payload = packet[offset..end];
        return true;
    }

    // 参考 RFC 3550 附录 A.1。只暂存一组连续包，复制载荷以保留首个 SPS/PPS 和关键帧。
    private sealed class PortCandidate
    {
        private const int RequiredPackets = 3;
        private const int WindowMs = 1000;
        private readonly ArrayBufferWriter<byte> _pending = new();
        private (int Port, uint Source, int Type) _stream;
        private long _start;
        private ushort _next;
        private int _count;

        internal ReadOnlyMemory<byte> Payload => _pending.WrittenMemory;

        internal bool Observe(int port, uint source, int type, ushort sequence, long nowMs, ReadOnlySpan<byte> ts)
        {
            // 学习新端口前逐包检查明文 TS 头及适配字段边界。
            for (var i = 0; i < ts.Length; i += TsPacketSize)
            {
                var flags = ts[i + 3];
                if ((ts[i + 1] & 0x80) != 0 || (flags & 0xc0) != 0) return false;
                var hasPayload = (flags & 0x10) != 0;
                var hasAdaptation = (flags & 0x20) != 0;
                var offset = hasAdaptation ? 5 + ts[i + 4] : 4;
                if (hasPayload ? offset >= TsPacketSize : offset != TsPacketSize) return false;
            }
            var sameStream = _stream == (port, source, type) && nowMs - _start <= WindowMs;
            var gap = unchecked((ushort)(sequence - _next));
            if (sameStream && gap >= 0x8000) return false;
            if (!sameStream || gap != 0)
            {
                _pending.ResetWrittenCount();
                _stream = (port, source, type);
                _start = nowMs;
                _count = 0;
            }
            _pending.Write(ts);
            _next = unchecked((ushort)(sequence + 1));
            _count++;
            return _count == RequiredPackets;
        }
    }

    internal bool AcceptSenderReport(IPEndPoint sender, ReadOnlySpan<byte> packet)
    {
        if (!sender.Address.Equals(_peerIp) || sender.Port == 0 ||
            (_rtcpSourcePort.HasValue && sender.Port != _rtcpSourcePort))
            return false;
        if (packet.Length < 28 || packet[0] >> 6 != 2 || packet[1] != 200) return false;
        var length = (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) + 1) * 4;
        var reportCount = packet[0] & 0x1f;
        if (length < 28 + 24 * reportCount || length > packet.Length) return false;
        _rtcpSourcePort ??= sender.Port;
        if (RtcpEndpoint != null && !ReceivedMedia)
            _reportSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        return true;
    }
}
