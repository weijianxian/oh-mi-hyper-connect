namespace OhMyHyperConnect.Core.Devices;

// H.264 7.3.2.1.1、7.4.2.1.1。只读取投屏解码所需的尺寸和裁剪信息。
internal ref struct H264SequenceParameterSet(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _bit;

    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> data)
    {
        try
        {
            var sps = new H264SequenceParameterSet(data);
            return sps.Parse();
        }
        catch (InvalidDataException)
        {
            return default;
        }
    }

    private (int Width, int Height) Parse()
    {
        int profile = Bits(8);
        Bits(16); // 约束标志、level_idc
        ExpGolomb(); // seq_parameter_set_id
        int chroma = 1;
        if (profile == 100) // High
        {
            chroma = ExpGolomb();
            if (chroma > 1)
                return default;
            ExpGolomb(); // bit_depth_luma_minus8
            ExpGolomb(); // bit_depth_chroma_minus8
            Bits(1);
            if (Bits(1) != 0)
            {
                for (int i = 0; i < 8; i++)
                {
                    if (Bits(1) != 0)
                        SkipScalingList(i < 6 ? 16 : 64);
                }
            }
        }
        else if (profile is not (66 or 77 or 88))
        {
            return default;
        }

        ExpGolomb(); // log2_max_frame_num_minus4
        int order = ExpGolomb();
        if (order == 0)
            ExpGolomb();
        else if (order == 1)
        {
            Bits(1);
            ExpGolomb();
            ExpGolomb();
            int cycle = ExpGolomb();
            if (cycle > 255)
                return default;
            for (int i = 0; i < cycle; i++)
                ExpGolomb();
        }
        else if (order != 2)
            return default;

        ExpGolomb(); // max_num_ref_frames
        Bits(1);
        int columns = ExpGolomb() + 1;
        int rows = ExpGolomb() + 1;
        int frameFactor = 2 - Bits(1); // frame_mbs_only_flag
        if (frameFactor == 2)
            Bits(1);
        Bits(1); // direct_8x8_inference_flag
        int width = columns * 16;
        int height = rows * 16 * frameFactor;
        if (Bits(1) != 0)
        {
            int unit = chroma == 0 ? 1 : 2;
            width -= (ExpGolomb() + ExpGolomb()) * unit;
            height -= (ExpGolomb() + ExpGolomb()) * unit * frameFactor;
        }
        return width is > 0 and <= 8192 && height is > 0 and <= 8192 ? (width, height) : default;
    }

    private void SkipScalingList(int size)
    {
        int scale = 8;
        for (int i = 0; i < size && scale != 0; i++)
        {
            int code = ExpGolomb();
            int delta = (code & 1) == 0 ? -code / 2 : (code + 1) / 2;
            scale = (scale + delta) & 255;
        }
    }

    private int ExpGolomb()
    {
        int zeros = 0;
        while (Bits(1) == 0)
        {
            if (++zeros > 24)
                throw new InvalidDataException();
        }
        return (1 << zeros) - 1 + Bits(zeros);
    }

    private int Bits(int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
        {
            int index = _bit / 8;
            // 在字节边界跳过防竞争字节 00 00 03 中的 03。
            if (_bit % 8 == 0 && index >= 2 && index < _data.Length &&
                _data[index - 2] == 0 && _data[index - 1] == 0 && _data[index] == 3)
            {
                index++;
                _bit += 8;
            }
            if (index >= _data.Length)
                throw new InvalidDataException();
            value = (value << 1) | ((_data[index] >> (7 - _bit % 8)) & 1);
            _bit++;
        }
        return value;
    }
}
