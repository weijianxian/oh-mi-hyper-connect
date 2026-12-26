using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// 依据 HyperClix 37d8b46 的 camera_ts 与 wfd/handlers。密钥只来自本次 configure 回执。
internal sealed class XiaomiCameraStream : IDisposable
{
    internal const string ContentProtection = "4 1 0 1 1 1 0 0";

    private readonly Aes _aes;
    private readonly int _port;
    private readonly int _width;
    private readonly int _height;
    private readonly CameraCodec _codec;
    private readonly string _videoFormats;

    private XiaomiCameraStream(int port, int width, int height, CameraCodec codec, byte[] key)
    {
        _port = port;
        _width = width;
        _height = height;
        _codec = codec;
        var mode = (width, height) switch
        {
            (1280, 720) => "28 00 03 1f 00000060",
            (1920, 1080) => "40 00 03 1f 00000180",
            (640, 480) => "00 00 03 1f 00000001",
            _ => throw new CameraUnavailableException($"暂不支持手机返回的 {width} × {height} 预览，请重新打开相机。")
        };
        _videoFormats = mode + " 00000000 00000000 00 0000 0000 00 none none";
        _aes = Aes.Create();
        _aes.SetKey(key);
    }

    internal static XiaomiCameraStream FromConfiguration(JsonElement result, IPAddress phone,
        CameraSelection selection = default)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("ip", out var address) || !IPAddress.TryParse(address.GetString(), out var ip) ||
            !phone.Equals(ip) || !result.TryGetProperty("port", out var endpoint) ||
            !endpoint.TryGetInt32(out var port) || port is <= 0 or > ushort.MaxValue)
            throw new CameraUnavailableException("相机预览地址与当前手机连接不匹配。");

        var (width, height) = OutputSize(result, selection);

        var codec = CameraCodec.H264;
        if (result.TryGetProperty("videoFormat", out var format) && format.ValueKind == JsonValueKind.String)
        {
            var name = format.GetString()!.ToLowerInvariant();
            if (name.Contains("hevc") || name.Contains("h265") || name.Contains("h.265")) codec = CameraCodec.Hevc;
            else if (!name.Contains("avc") && !name.Contains("h264") && !name.Contains("h.264"))
                throw new CameraUnavailableException("手机返回了不支持的相机视频格式。");
        }

        byte[] key = result.GetProperty("encryptKey").GetBytesFromBase64();
        try
        {
            if (key.Length != 16) throw new InvalidDataException("相机预览密钥长度无效。");
            return new XiaomiCameraStream(port, width, height, codec, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static (int Width, int Height) OutputSize(JsonElement result, CameraSelection selection)
    {
        if (!result.TryGetProperty("outputStreams", out var streams)) return selection.Size;
        if (streams.ValueKind == JsonValueKind.Array)
        {
            if (streams.GetArrayLength() == 0) return selection.Size;
            var output = streams[0];
            if (output.ValueKind == JsonValueKind.Object &&
                output.TryGetProperty("width", out var widthValue) && widthValue.ValueKind == JsonValueKind.Number &&
                output.TryGetProperty("height", out var heightValue) && heightValue.ValueKind == JsonValueKind.Number &&
                widthValue.TryGetInt32(out var width) && width > 0 &&
                heightValue.TryGetInt32(out var height) && height > 0)
                return (width, height);
        }
        throw new CameraUnavailableException("手机返回的相机预览尺寸无效，请重新打开预览。");
    }

    internal async Task PlayAsync(IPAddress local, IPAddress phone, CameraSelection selection,
        Action<CameraSelection, CameraFrame> display, CancellationToken token,
        Func<CameraSelection, bool>? needsKeyFrame = null)
    {
        MediaTrace.Log.Packet($"Camera stream {_codec} {_width}x{_height} port={_port}");
        int packets = 0, rejected = 0, frames = 0;
        var video = new CameraVideoReader(_codec, _width, _height, frame =>
        {
            if (token.IsCancellationRequested) return;
            if (frame.Width != _width || frame.Height != _height)
                throw new CameraUnavailableException($"手机画面与协商的 {_width} × {_height} 不符，请重新打开预览。");
            frames++;
            if (frames <= 2 || frames % 120 == 0)
                MediaTrace.Log.Packet($"Camera video frames={frames} key={frame.IsKeyFrame} PES={packets} invalid={rejected}");
            display(selection, frame);
        });
        var demuxer = new MpegTsDemuxer(Decode, video.RequireKeyFrame, video.ResetParameters);
        try
        {
            await WfdReceiver.RunAsync(local, phone, _port, data => demuxer.Push(data.Span), token, _videoFormats,
                () => video.NeedsKeyFrame || needsKeyFrame?.Invoke(selection) == true);
        }
        catch (ScreenConnectionException) when (!token.IsCancellationRequested)
        {
            throw new CameraUnavailableException("相机视频传输中断，请检查手机和电脑的局域网连接及 UDP 权限。");
        }

        void Decode(ReadOnlySpan<byte> pes, long? pts)
        {
            packets++;
            if (!TryReadIv(pes, out var iv))
            {
                rejected++;
                if (rejected <= 2 || rejected % 120 == 0)
                    MediaTrace.Log.Packet($"Camera invalid PES header count={rejected} bytes={pes.Length}");
                video.RequireKeyFrame();
                return;
            }
            if (packets <= 2 || packets % 120 == 0)
                MediaTrace.Log.Packet($"Camera PES count={packets} bytes={pes.Length} pts={pts.HasValue} frames={frames}");
            var payload = pes[(9 + pes[8])..];
            // 手机逐 PES 使用独立 IV，只保护完整的 16 字节块，末尾不足一块的部分原样保留。
            int encrypted = payload.Length & ~15;
            var buffer = ArrayPool<byte>.Shared.Rent(payload.Length);
            try
            {
                var clear = buffer.AsSpan(0, payload.Length);
                if (encrypted != 0 && _aes.DecryptCbc(payload[..encrypted], iv, clear, PaddingMode.None) != encrypted)
                {
                    video.RequireKeyFrame();
                    return;
                }
                payload[encrypted..].CopyTo(clear[encrypted..]);
                video.Read(clear, pts);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }

    private static bool TryReadIv(ReadOnlySpan<byte> pes, out ReadOnlySpan<byte> iv)
    {
        iv = default;
        if (pes.Length < 9 || pes[3] is < 0xe0 or > 0xef || (pes[7] & 1) == 0) return false;
        int end = 9 + pes[8];
        if (end >= pes.Length) return false;

        int flags = pes[7];
        int offset = 9 + ((flags >> 6) switch { 2 => 5, 3 => 10, _ => 0 });
        if ((flags & 0x20) != 0) offset += 6;
        if ((flags & 0x10) != 0) offset += 3;
        if ((flags & 0x08) != 0) offset++;
        if ((flags & 0x04) != 0) offset++;
        if ((flags & 0x02) != 0) offset += 2;
        if (offset + 17 > end || (pes[offset] & 0x80) == 0) return false;
        iv = pes.Slice(offset + 1, 16);
        return true;
    }

    public void Dispose() => _aes.Dispose();
}
