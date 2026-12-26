using System.Buffers;
using System.Buffers.Binary;

namespace OhMyHyperConnect.Core.Devices;

// WFD 的 TS 输入和视频 PES 识别参考 HyperClix 37d8b46 (MIT)，
// crates/hyperclix-media/src/{wfd/handlers.rs,camera_ts.rs}，Copyright (c) 2026 linglitel。
// 一路 H.264 与可选的 AAC 分别维护 PID、连续计数和组帧状态。
public sealed class MpegTsDemuxer
{
    private const int PacketSize = 188;
    private static ReadOnlySpan<byte> PesStartCode => [0, 0, 1];
    private readonly PesStream _video;
    private readonly H264FrameReader? _h264;
    private PesStream? _audio;
    private readonly Dictionary<int, (int Counter, int Length, int LastOffset)> _partialPrefixes = [];

    public MpegTsDemuxer(Action<H264Frame> onFrame) : this(onFrame, null) { }

    public MpegTsDemuxer(Action<H264Frame> onFrame, ScreenAudioHandler? onAudio)
    {
        _h264 = new H264FrameReader(onFrame);
        _video = new PesStream(true, _h264.Read, _h264.RequireKeyFrame, _h264.ResetParameters);
        SetAudioHandler(onAudio);
    }

    /// <summary>同步交付含扩展头的完整视频 PES，供预览流读取逐包元数据。数据只在回调期间有效。</summary>
    public MpegTsDemuxer(Action<ReadOnlySpan<byte>, long?> onVideoPes, Action onLoss, Action onStreamChanged)
    {
        _video = new PesStream(true, onVideoPes, onLoss, onStreamChanged, includeHeader: true);
    }

    /// <summary>内置 H.264 解析器的恢复需求。使用完整 PES 回调时由外部视频解析器提供。</summary>
    public bool NeedsKeyFrame => _h264?.NeedsKeyFrame == true;

    /// <summary>与 Push 串行调用。静音时丢弃未完成的音频 PES 和 AAC 帧，恢复时等新的 PES 起点。</summary>
    public void SetAudioHandler(ScreenAudioHandler? onAudio)
    {
        if (onAudio == null)
        {
            _audio = null;
            return;
        }
        var audio = new ScreenAacReader(onAudio);
        _audio = new PesStream(false, audio.Read, audio.Reset);
    }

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
        var stream = pid == _video.Pid ? _video : pid == _audio?.Pid ? _audio : null;
        bool start = (packet[1] & 0x40) != 0;
        bool hasPayload = (packet[3] & 0x10) != 0;
        bool hasAdaptation = (packet[3] & 0x20) != 0;
        int offset = hasAdaptation ? 5 + packet[4] : 4;
        bool invalid = (packet[1] & 0x80) != 0 || (packet[3] & 0xc0) != 0 ||
            offset > PacketSize || (hasPayload && offset == PacketSize) || (!hasAdaptation && !hasPayload);
        if (invalid || (hasAdaptation && packet[4] > 0 && (packet[5] & 0x80) != 0))
        {
            _partialPrefixes.Remove(pid);
            stream?.Discard();
            if (invalid)
                return;
        }
        if (!hasPayload || pid is 0 or 0x1fff)
            return;

        var payload = packet[offset..];
        int counter = packet[3] & 0x0f;
        stream ??= SelectStream(pid, counter, start, payload);
        stream?.Push(counter, start, payload);
    }

    private PesStream? SelectStream(int pid, int counter, bool start, ReadOnlySpan<byte> payload)
    {
        // 首包可能只容纳部分起始码。等同一 PID 的连续包给出 stream_id 再切换对应的流。
        int matched = 0;
        if (_partialPrefixes.TryGetValue(pid, out var prefix))
        {
            if (!start && counter == prefix.Counter && prefix.LastOffset > 0 &&
                payload.SequenceEqual(PesStartCode[prefix.LastOffset..prefix.Length]))
                return null;
            _partialPrefixes.Remove(pid);
            if (!start && counter == ((prefix.Counter + 1) & 0x0f))
                matched = prefix.Length;
        }
        if (!start && matched == 0)
            return null;
        if (matched + payload.Length <= PesStartCode.Length)
        {
            if (PesStartCode[matched..].StartsWith(payload))
                _partialPrefixes[pid] = (counter, matched + payload.Length, matched);
            return null;
        }
        var remaining = PesStartCode[matched..];
        if (!payload.StartsWith(remaining)) return null;
        var id = payload[remaining.Length];
        var stream = _video.Accepts(id) ? _video : _audio;
        if (stream == null || !stream.Accepts(id)) return null;
        stream.Select(pid, matched);
        return stream;
    }

    private void DiscardAll()
    {
        _partialPrefixes.Clear();
        _video.Discard();
        _audio?.Discard();
    }

    private sealed class PesStream(bool video, Action<ReadOnlySpan<byte>, long?> read, Action onLoss,
        Action? onSwitch = null, bool includeHeader = false)
    {
        private readonly ArrayBufferWriter<byte> _pes = new();
        private readonly byte[] _lastPayload = new byte[PacketSize - 4];
        private int _lastPayloadLength;
        private bool _lastStart;
        private int _counter = -1;
        public int Pid { get; private set; } = -1;
        private int PesLength => BinaryPrimitives.ReadUInt16BigEndian(_pes.WrittenSpan[4..]);

        public bool Accepts(byte id) => video ? id is >= 0xe0 and <= 0xef : id is >= 0xc0 and <= 0xdf;

        public void Select(int pid, int matched)
        {
            Discard();
            onSwitch?.Invoke();
            Pid = pid;
            _pes.Write(PesStartCode[..matched]);
        }

        public void Discard()
        {
            _pes.ResetWrittenCount();
            _counter = -1;
            onLoss();
        }

        public void Push(int counter, bool start, ReadOnlySpan<byte> payload)
        {
            // 丢失 15 个载荷包后，新起始包可能与上一包同号。仅忽略内容也相同的重传。
            if (counter == _counter && start == _lastStart &&
                payload.SequenceEqual(_lastPayload.AsSpan(0, _lastPayloadLength)))
                return;
            if (_counter >= 0 && counter != ((_counter + 1) & 0x0f))
                Discard();
            _counter = counter;
            _lastStart = start;
            _lastPayloadLength = payload.Length;
            payload.CopyTo(_lastPayload);

            if (start && _pes.WrittenCount > 0)
            {
                // 只有视频允许零长度 PES，需等待下一个起始包来确定其末尾。
                if (video && _pes.WrittenCount >= 6 && PesLength == 0)
                    FinishPes(_pes.WrittenSpan);
                else
                    onLoss();
                _pes.ResetWrittenCount();
            }
            if (!start && _pes.WrittenCount == 0) return;
            if (video && _pes.WrittenCount + payload.Length > 4 * 1024 * 1024)
            {
                Discard();
                return;
            }

            _pes.Write(payload);
            if (_pes.WrittenCount < 6) return;
            int length = PesLength;
            if (length == 0)
            {
                if (!video) Discard();
                return;
            }
            if (_pes.WrittenCount < length + 6) return;
            FinishPes(_pes.WrittenSpan[..(length + 6)]);
            _pes.ResetWrittenCount();
        }

        private void FinishPes(ReadOnlySpan<byte> pes)
        {
            if (pes.Length < 9 || !pes.StartsWith(PesStartCode) || !Accepts(pes[3]) ||
                (pes[6] & 0xf0) != 0x80 || 9 + pes[8] >= pes.Length)
            {
                onLoss();
                return;
            }

            long? pts = null;
            int flags = pes[7] >> 6;
            if (flags != 0)
            {
                if (flags == 1 || pes[8] < (flags == 3 ? 10 : 5) ||
                    (pes[9] >> 4) != flags || (pes[9] & pes[11] & pes[13] & 1) == 0)
                {
                    onLoss();
                    return;
                }
                long high = (pes[9] >> 1) & 7;
                long middle = BinaryPrimitives.ReadUInt16BigEndian(pes[10..]) >> 1;
                long low = BinaryPrimitives.ReadUInt16BigEndian(pes[12..]) >> 1;
                pts = (high << 30) | (middle << 15) | low;
            }
            read(includeHeader ? pes : pes[(9 + pes[8])..], pts);
        }
    }
}
