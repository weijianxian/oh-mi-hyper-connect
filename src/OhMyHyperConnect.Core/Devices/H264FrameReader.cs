namespace OhMyHyperConnect.Core.Devices;

public sealed record H264Frame(
    byte[] Data, int Width, int Height, TimeSpan Timestamp, TimeSpan Duration,
    bool IsKeyFrame, bool Discontinuous);

// Annex B 起始码和参数集识别参考 HyperClix 37d8b46 (MIT)，
// crates/hyperclix-media/src/wfd/handlers.rs，Copyright (c) 2026 linglitel。
internal sealed class H264FrameReader(Action<H264Frame> onFrame)
{
    private const int ClockRate = 90_000;
    private const int DefaultInterval = ClockRate / 30;
    private const long PtsMask = (1L << 33) - 1;
    private byte[] _sps = [];
    private byte[] _pps = [];
    private (int Width, int Height) _size;
    private bool _waitingForKeyFrame = true;
    private bool _sawPicture;
    private long? _previousPts;
    private long _clock = -1;

    // 首次选择 PID 和单独收到参数集时也在等待 IDR。见过视频切片才需要反馈恢复。
    public bool NeedsKeyFrame => _sawPicture && _waitingForKeyFrame;

    public void RequireKeyFrame() => _waitingForKeyFrame = true;

    public void ResetParameters()
    {
        _sps = [];
        _pps = [];
        RequireKeyFrame();
    }

    // WFD 每个视频 PES 携带一个访问单元。参数集也可能单独发送。
    public void Read(ReadOnlySpan<byte> data, long? pts)
    {
        bool hasSps = false;
        bool hasPps = false;
        int insertAt = 0;
        int start = FindStartCode(data, 0);
        if (start < 0)
            RequireKeyFrame();
        while (start >= 0)
        {
            int header = start + (data[start + 2] == 1 ? 3 : 4);
            if (header + 1 >= data.Length || (data[header] & 0x80) != 0)
            {
                RequireKeyFrame();
                return;
            }

            int type = data[header] & 0x1f;
            if (type is 1 or 5)
            {
                _sawPicture = true;
                bool keyFrame = type == 5;
                if (_sps.Length == 0 || _pps.Length == 0 || (_waitingForKeyFrame && !keyFrame))
                    return;
                // 保留同一画面的所有切片。在 AUD 之后按 SPS、PPS 的顺序补齐参数集。
                byte[] frame;
                if (keyFrame && (!hasSps || !hasPps))
                {
                    ReadOnlySpan<byte> sps = hasSps ? [] : _sps;
                    ReadOnlySpan<byte> pps = hasPps ? [] : _pps;
                    frame = [.. data[..insertAt], .. sps, .. pps, .. data[insertAt..]];
                }
                else
                    frame = data.ToArray();
                Emit(frame, pts, keyFrame);
                return;
            }

            int next = FindStartCode(data, header + 1);
            int end = next < 0 ? data.Length : next;
            if (type is 9 or 7)
                insertAt = end;
            if (type is 7 or 8)
            {
                hasSps |= type == 7;
                hasPps |= type == 8;
                if (!UpdateParameter(data[start..end], header - start))
                {
                    ResetParameters();
                    return;
                }
            }
            start = next;
        }
    }

    private bool UpdateParameter(ReadOnlySpan<byte> parameter, int header)
    {
        if (parameter.Length <= header + 1 || parameter.Length > 4096)
            return false;

        // Annex B 的三、四字节起始码和末尾填充零不改变参数集内容。
        bool isSps = (parameter[header] & 0x1f) == 7;
        ReadOnlySpan<byte> cached = isSps ? _sps : _pps;
        if (parameter.Trim((byte)0).SequenceEqual(cached.Trim((byte)0)))
            return true;

        if (isSps)
        {
            _size = H264SequenceParameterSet.ReadSize(parameter[(header + 1)..]);
            if (_size == default)
                return false;
            _sps = parameter.ToArray();
        }
        else
        {
            _pps = parameter.ToArray();
        }
        RequireKeyFrame();
        return true;
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int offset)
    {
        ReadOnlySpan<byte> prefix = [0, 0, 1];
        int index = data[offset..].IndexOf(prefix);
        if (index < 0)
            return -1;
        int start = offset + index;
        return start > offset && data[start - 1] == 0 ? start - 1 : start;
    }

    private void Emit(byte[] data, long? pts, bool keyFrame)
    {
        // 以首帧为零点，处理 33 位 PTS 回绕。缺失、回退或重置时沿用 WFD 的 30 fps。
        long interval = ((pts - _previousPts) & PtsMask) ?? DefaultInterval;
        if (interval is <= 0 or > ClockRate)
            interval = DefaultInterval;
        _previousPts = pts;
        _clock = _clock < 0 ? 0 : _clock + interval;
        var timestamp = TimeSpan.FromSeconds((double)_clock / ClockRate);
        var duration = TimeSpan.FromSeconds((double)interval / ClockRate);
        var frame = new H264Frame(data, _size.Width, _size.Height, timestamp, duration, keyFrame, _waitingForKeyFrame);
        _waitingForKeyFrame = false;
        onFrame(frame);
    }
}
