using System.Buffers;
using System.Buffers.Binary;

namespace OhMyHyperConnect.Core.Devices;

// WFD 的 TS 输入和视频 PES 识别参考 HyperClix 37d8b46 (MIT)，
// crates/hyperclix-media/src/{wfd/handlers.rs,camera_ts.rs}，Copyright (c) 2026 linglitel。
// 这里按单路明文 H.264 投屏流组帧，长度已知的 PES 收齐即交付。
public sealed class MpegTsDemuxer(Action<H264Frame> onFrame)
{
    private const int PacketSize = 188;
    private const int MaxPesSize = 4 * 1024 * 1024;
    private static ReadOnlySpan<byte> PesStartCode => [0, 0, 1];
    private readonly ArrayBufferWriter<byte> _pes = new();
    private readonly H264FrameReader _video = new(onFrame);
    private readonly Dictionary<int, (int Counter, int Length, int LastOffset)> _partialPrefixes = [];
    private readonly byte[] _lastPayload = new byte[PacketSize - 4];
    private int _lastPayloadLength;
    private bool _lastStart;
    private int _videoPid = -1;
    private int _counter = -1;

    public void Push(ReadOnlySpan<byte> transportStream)
    {
        while (transportStream.Length >= PacketSize)
        {
            ReadPacket(transportStream[..PacketSize]);
            transportStream = transportStream[PacketSize..];
        }
        if (!transportStream.IsEmpty)
            DiscardAll();
    }

    private void ReadPacket(ReadOnlySpan<byte> packet)
    {
        if (packet[0] != 0x47)
        {
            DiscardAll();
            return;
        }

        int pid = BinaryPrimitives.ReadUInt16BigEndian(packet[1..]) & 0x1fff;
        bool start = (packet[1] & 0x40) != 0;
        bool hasPayload = (packet[3] & 0x10) != 0;
        bool hasAdaptation = (packet[3] & 0x20) != 0;
        int offset = hasAdaptation ? 5 + packet[4] : 4;
        bool invalid = (packet[1] & 0x80) != 0 || (packet[3] & 0xc0) != 0 ||
            offset > PacketSize || (hasPayload && offset == PacketSize) || (!hasAdaptation && !hasPayload);
        if (invalid || (hasAdaptation && packet[4] > 0 && (packet[5] & 0x80) != 0))
        {
            _partialPrefixes.Remove(pid);
            if (pid == _videoPid)
                DiscardVideo();
            if (invalid)
                return;
        }
        if (!hasPayload || pid is 0 or 0x1fff)
            return;

        var payload = packet[offset..];
        int counter = packet[3] & 0x0f;
        if (pid != _videoPid && !TrySelectVideoPid(pid, counter, start, payload))
            return;
        // 连续计数器只有 4 位。丢失 15 个载荷包后，新的 IDR 起始包也会与上一包同号。
        if (counter == _counter && start == _lastStart &&
            payload.SequenceEqual(_lastPayload.AsSpan(0, _lastPayloadLength)))
            return;
        if (_counter >= 0 && counter != ((_counter + 1) & 0x0f))
            DiscardVideo();
        _counter = counter;
        _lastStart = start;
        _lastPayloadLength = payload.Length;
        payload.CopyTo(_lastPayload);

        if (start && _pes.WrittenCount > 0)
        {
            // PES_packet_length 为零时，下一次起始标志才界定上一帧的末尾。
            if (_pes.WrittenCount >= 6 && PesLength == 0)
                FinishPes(_pes.WrittenSpan);
            else
                _video.RequireKeyFrame();
            _pes.ResetWrittenCount();
        }
        if (!start && _pes.WrittenCount == 0)
            return;
        if (_pes.WrittenCount + payload.Length > MaxPesSize)
        {
            DiscardVideo();
            return;
        }

        _pes.Write(payload);
        if (_pes.WrittenCount < 6)
            return;
        int length = PesLength;
        if (length != 0 && _pes.WrittenCount >= length + 6)
        {
            FinishPes(_pes.WrittenSpan[..(length + 6)]);
            _pes.ResetWrittenCount();
        }
    }

    private int PesLength => BinaryPrimitives.ReadUInt16BigEndian(_pes.WrittenSpan[4..]);

    private bool TrySelectVideoPid(int pid, int counter, bool start, ReadOnlySpan<byte> payload)
    {
        // 首包可能只容纳部分起始码。等同一 PID 的连续包给出视频 stream_id 再切换。
        int matched = 0;
        if (_partialPrefixes.TryGetValue(pid, out var prefix))
        {
            if (!start && counter == prefix.Counter && prefix.LastOffset > 0 &&
                payload.SequenceEqual(PesStartCode[prefix.LastOffset..prefix.Length]))
                return false;
            _partialPrefixes.Remove(pid);
            if (!start && counter == ((prefix.Counter + 1) & 0x0f))
                matched = prefix.Length;
        }
        if (!start && matched == 0)
            return false;
        if (matched + payload.Length <= PesStartCode.Length)
        {
            if (PesStartCode[matched..].StartsWith(payload))
                _partialPrefixes[pid] = (counter, matched + payload.Length, matched);
            return false;
        }
        if (!IsVideoPes(payload, matched))
            return false;

        DiscardAll();
        _video.ResetParameters();
        _videoPid = pid;
        _pes.Write(PesStartCode[..matched]);
        return true;
    }

    private static bool IsVideoPes(ReadOnlySpan<byte> data, int matched = 0)
    {
        var remaining = PesStartCode[matched..];
        return data.Length > remaining.Length && data.StartsWith(remaining) &&
            data[remaining.Length] is >= 0xe0 and <= 0xef;
    }

    private void FinishPes(ReadOnlySpan<byte> pes)
    {
        if (pes.Length < 9 || !IsVideoPes(pes) || (pes[6] & 0xf0) != 0x80 || 9 + pes[8] >= pes.Length)
        {
            _video.RequireKeyFrame();
            return;
        }

        long? pts = null;
        int flags = pes[7] >> 6;
        if (flags != 0)
        {
            if (flags == 1 || pes[8] < (flags == 3 ? 10 : 5) ||
                (pes[9] >> 4) != flags || (pes[9] & pes[11] & pes[13] & 1) == 0)
            {
                _video.RequireKeyFrame();
                return;
            }
            long high = (pes[9] >> 1) & 7;
            long middle = BinaryPrimitives.ReadUInt16BigEndian(pes[10..]) >> 1;
            long low = BinaryPrimitives.ReadUInt16BigEndian(pes[12..]) >> 1;
            pts = (high << 30) | (middle << 15) | low;
        }
        _video.Read(pes[(9 + pes[8])..], pts);
    }

    private void DiscardAll()
    {
        _partialPrefixes.Clear();
        DiscardVideo();
    }

    // 当前视频 PID 的丢包不影响其他 PID 正在拼接的 PES 起始码。
    private void DiscardVideo()
    {
        _pes.ResetWrittenCount();
        _counter = -1;
        _video.RequireKeyFrame();
    }
}
