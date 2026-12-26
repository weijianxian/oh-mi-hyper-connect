namespace OhMyHyperConnect.Core.Devices;

/// <summary>同步交付一帧带 ADTS 头的 48 kHz 双声道 AAC-LC（1024 个采样）。缓冲区仅在回调内有效。</summary>
public delegate void ScreenAudioHandler(ReadOnlySpan<byte> adtsFrame, bool discontinuous);

// WFD 的 AAC 模式 00000001。按 ADTS 的 13 位长度拆帧，兼容一个 PES 多帧以及跨 PES 的帧。
internal sealed class ScreenAacReader(ScreenAudioHandler onFrame)
{
    private const int HeaderSize = 7;
    private const long PtsMask = (1L << 33) - 1;
    private const int FrameTicks = 90_000 * 1024 / 48_000;
    private readonly byte[] _frame = new byte[0x1fff];
    private int _count;
    private int _size;
    private long? _nextPts;
    private bool _discontinuous = true;

    public void Reset()
    {
        _count = _size = 0;
        _nextPts = null;
        _discontinuous = true;
    }

    public void Read(ReadOnlySpan<byte> data, long? pts)
    {
        while (!data.IsEmpty)
        {
            // PTS 属于在这个 PES 内开始的第一个访问单元。短时抖动不重置解码器。
            if (_count == 0 && pts.HasValue)
            {
                if (_nextPts is long expected)
                {
                    var delta = (pts.Value - expected) & PtsMask;
                    if (delta > FrameTicks / 2 && delta <= PtsMask - FrameTicks / 2)
                        _discontinuous = true;
                }
                _nextPts = pts;
                pts = null;
            }

            var needed = (_size == 0 ? HeaderSize : _size) - _count;
            int take = Math.Min(data.Length, needed);
            data[..take].CopyTo(_frame.AsSpan(_count));
            _count += take;
            data = data[take..];
            if (_count < HeaderSize) return;
            if (_size == 0)
            {
                _size = ReadSize(_frame);
                if (_size == 0)
                {
                    Reset();
                    return;
                }
            }
            if (_count < _size) continue;
            onFrame(_frame.AsSpan(0, _size), _discontinuous);
            _discontinuous = false;
            _nextPts = (_nextPts + FrameTicks) & PtsMask;
            _count = _size = 0;
        }
    }

    private static int ReadSize(ReadOnlySpan<byte> header)
    {
        // MPEG-2 或 MPEG-4，layer=0、profile=LC、频率索引 3、声道配置 2，每帧一个原始数据块。
        if (header[0] != 0xff || (header[1] & 0xf6) != 0xf0 ||
            (header[2] & 0xfd) != 0x4c || (header[3] >> 6) != 2 || (header[6] & 3) != 0)
            return 0;
        int length = ((header[3] & 3) << 11) | (header[4] << 3) | (header[5] >> 5);
        int headerLength = (header[1] & 1) == 0 ? 9 : HeaderSize;
        return length > headerLength ? length : 0;
    }
}
