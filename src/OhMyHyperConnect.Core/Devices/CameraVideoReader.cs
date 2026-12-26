namespace OhMyHyperConnect.Core.Devices;

/// <summary>每次镜头协商独占一组参数集和时钟。输入是已经解密的一帧 Annex B 视频。</summary>
public sealed class CameraVideoReader
{
    private readonly H264FrameReader? _avc;
    private readonly HevcReader? _hevc;

    public CameraVideoReader(CameraCodec codec, int width, int height, Action<CameraFrame> display)
    {
        if (codec == CameraCodec.Hevc)
            _hevc = new HevcReader(width, height, display);
        else
            _avc = new H264FrameReader(frame => display(new CameraFrame(CameraCodec.H264,
                frame.Width, frame.Height, frame.Data, frame.Timestamp, frame.Duration,
                frame.IsKeyFrame, frame.Discontinuous)));
    }

    public bool NeedsKeyFrame => _avc?.NeedsKeyFrame ?? _hevc!.NeedsKeyFrame;

    public void RequireKeyFrame()
    {
        _avc?.RequireKeyFrame();
        _hevc?.RequireKeyFrame();
    }

    public void ResetParameters()
    {
        _avc?.ResetParameters();
        _hevc?.ResetParameters();
    }

    public void Read(ReadOnlySpan<byte> picture, long? pts)
    {
        if (picture.IsEmpty) RequireKeyFrame();
        else if (_avc != null) _avc.Read(picture, pts);
        else _hevc!.Read(picture, pts);
    }

    // H.265 的参数集有三种，IRAP 不限于 IDR。尺寸使用本次 configure 协商的预览规格。
    private sealed class HevcReader(int width, int height, Action<CameraFrame> display)
    {
        private readonly byte[][] _parameters = [[], [], []];
        private bool _waiting = true;
        private bool _sawPicture;
        private long? _lastPts;
        private long _ticks = -1;

        public bool NeedsKeyFrame => _sawPicture && _waiting;

        public void RequireKeyFrame() => _waiting = true;

        public void ResetParameters()
        {
            for (var i = 0; i < _parameters.Length; i++) _parameters[i] = [];
            _waiting = true;
        }

        public void Read(ReadOnlySpan<byte> picture, long? pts)
        {
            ReadOnlySpan<byte> startCode = [0, 0, 1];
            var start = picture.IndexOf(startCode);
            if (start < 0 || picture[..start].ContainsAnyExcept((byte)0))
            {
                RequireKeyFrame();
                return;
            }

            while (start >= 0)
            {
                var header = start + startCode.Length;
                if (picture.Length - header < 3 || (picture[header] & 0x80) != 0 || (picture[header + 1] & 7) == 0)
                {
                    RequireKeyFrame();
                    return;
                }
                int type = (picture[header] >> 1) & 63;
                if (type < 32)
                {
                    _sawPicture = true;
                    var key = type is >= 16 and <= 21;
                    if (_waiting && !key) return;
                    if (key && _parameters.Any(item => item.Length == 0)) return;

                    // 从关键帧恢复时把 VPS、SPS、PPS 各补一次，保留后续所有切片。
                    byte[] data = key
                        ? [.. _parameters[0], .. _parameters[1], .. _parameters[2], .. picture[start..]]
                        : picture.ToArray();
                    Emit(data, key, pts);
                    return;
                }

                var next = picture[(header + 2)..].IndexOf(startCode);
                var end = next < 0 ? picture.Length : header + 2 + next;
                if (type is >= 32 and <= 34)
                {
                    var parameter = picture[start..end].TrimEnd((byte)0);
                    if (parameter.Length is <= 5 or > 4096)
                    {
                        ResetParameters();
                        return;
                    }
                    var previous = _parameters[type - 32];
                    if (previous.Length == 0 || !parameter.SequenceEqual(previous.AsSpan(1)))
                    {
                        // IndexOf 统一从三字节起始码开始，输出参数集时恢复前导零。
                        _parameters[type - 32] = [0, .. parameter];
                        RequireKeyFrame();
                    }
                }
                start = next < 0 ? -1 : end;
            }
        }

        private void Emit(byte[] data, bool key, long? pts)
        {
            var interval = ((pts - _lastPts) & ((1L << 33) - 1)) ?? 3000;
            if (interval is <= 0 or > 90_000) interval = 3000;
            _lastPts = pts;
            _ticks = _ticks < 0 ? 0 : _ticks + interval;
            display(new CameraFrame(CameraCodec.Hevc, width, height, data,
                TimeSpan.FromSeconds(_ticks / 90_000d), TimeSpan.FromSeconds(interval / 90_000d), key, _waiting));
            _waiting = false;
        }
    }
}
