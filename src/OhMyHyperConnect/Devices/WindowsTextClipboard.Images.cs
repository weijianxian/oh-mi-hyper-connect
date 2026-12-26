using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using OhMyHyperConnect.Core.Devices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OhMyHyperConnect.Devices;

internal sealed partial class WindowsTextClipboard
{
    private const uint CfDib = 8;
    private const uint CfDibV5 = 17;
    private const int MaxPixels = 12 * 1024 * 1024;
    private const int FileHeaderBytes = 14;
    private const int DibV5Bytes = 124;

    private byte[]? ReadImage(CancellationToken token)
    {
        var png = _formats.Value.Png.Value;
        if (IsClipboardFormatAvailable(png) && ReadData(png, ReadPng, token) is { } image) return image;
        if (IsClipboardFormatAvailable(CfDibV5) && ReadData(CfDibV5, ReadDib, token) is { } dib) return dib;
        return IsClipboardFormatAvailable(CfDib) ? ReadData(CfDib, ReadDib, token) : null;
    }

    private static byte[]? ReadPng(nint pointer, nuint size)
    {
        if (size < 8 || size > (nuint)ClipboardContent.MaxImageBytes) return null;
        var png = new byte[(int)size];
        Marshal.Copy(pointer, png, 0, png.Length);
        return IsPng(png) ? png : null;
    }

    private static bool IsPng(ReadOnlySpan<byte> data) =>
        data is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..];

    private static bool SupportedSize(long width, long height) =>
        width is > 0 and <= 16_384 && height is > 0 and <= 16_384 && width * height <= MaxPixels;

    // 剪贴板里的 DIB 没有 BMP 文件头。只截取经过尺寸校验的像素区，舍弃附带的配置文件和尾部数据。
    private static byte[]? ReadDib(nint pointer, nuint size)
    {
        if (size < 40) return null;
        int header = Marshal.ReadInt32(pointer);
        if (header is not (40 or 108 or DibV5Bytes) || size < (nuint)header) return null;
        int width = Marshal.ReadInt32(pointer, 4);
        long height = Math.Abs((long)Marshal.ReadInt32(pointer, 8));
        int depth = Marshal.ReadInt16(pointer, 14);
        int compression = Marshal.ReadInt32(pointer, 16);
        if (!SupportedSize(width, height) || Marshal.ReadInt16(pointer, 12) != 1 ||
            depth is not (24 or 32) || compression is not (0 or 3) ||
            Marshal.ReadInt32(pointer, 32) != 0) return null;
        int prefix = header + (header == 40 && compression == 3 ? 12 : 0);
        int stride = (width * depth + 31) / 32 * 4;
        int length = prefix + stride * (int)height;
        if ((nuint)length > size) return null;
        var bmp = new byte[FileHeaderBytes + length];
        WriteBmpHeader(bmp, bmp.Length, FileHeaderBytes + prefix);
        Marshal.Copy(pointer, bmp, FileHeaderBytes, length);
        return bmp;
    }

    private static void WriteBmpHeader(Span<byte> header, int length, int pixelOffset)
    {
        "BM"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[2..], length);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..], pixelOffset);
    }

    private static Guid DecoderFor(ReadOnlySpan<byte> data)
    {
        if (IsPng(data)) return BitmapDecoder.PngDecoderId;
        if (data is [0xff, 0xd8, 0xff, ..]) return BitmapDecoder.JpegDecoderId;
        if (data.Length < FileHeaderBytes + 40 || !data.StartsWith("BM"u8)) return Guid.Empty;
        var dib = data[FileHeaderBytes..];
        var header = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if (header is not (40 or 108 or DibV5Bytes) || dib.Length < header) return Guid.Empty;
        // 禁止通过 BITMAPV5HEADER 的链接配置文件引用本机路径。
        if (header == DibV5Bytes && (BinaryPrimitives.ReadUInt32LittleEndian(dib[56..]) == 0x4c494e4b ||
            BinaryPrimitives.ReadUInt64LittleEndian(dib[112..]) != 0)) return Guid.Empty;
        return BitmapDecoder.BmpDecoderId;
    }

    private static async Task<ClipboardBitmap?> DecodeImageAsync(ReadOnlyMemory<byte> data, CancellationToken token,
        Guid? expectedCodec = null)
    {
        var codec = DecoderFor(data.Span);
        if (codec == Guid.Empty || expectedCodec != null && codec != expectedCodec) return null;
        token.ThrowIfCancellationRequested();
        try
        {
            using var input = MemoryMarshal.TryGetArray(data, out var segment)
                ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(data.ToArray(), writable: false);
            using var stream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token);
            uint width = decoder.OrientedPixelWidth;
            uint height = decoder.OrientedPixelHeight;
            if (decoder.FrameCount != 1 || !SupportedSize(width, height)) return null;
            var block = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            token.ThrowIfCancellationRequested();
            var pixels = block.DetachPixelData();
            if (pixels.Length != width * height * 4) return null;
            return new ClipboardBitmap(width, height, pixels);
        }
        catch (Exception error) when (InvalidImage(error)) { return null; }
    }

    internal static async Task<RandomAccessStreamReference?> CreateBitmapReferenceAsync(
        ReadOnlyMemory<byte> data, Guid expectedCodec, CancellationToken token)
    {
        if (data.Length is 0 or > ClipboardContent.MaxImageBytes) return null;
        var bitmap = await DecodeImageAsync(data, token, expectedCodec);
        if (bitmap == null) return null;

        // 只把已转正的像素和本机生成的 BMP 头交给系统。延迟粘贴时无需重开原文件。
        var stream = new InMemoryRandomAccessStream();
        try
        {
            token.ThrowIfCancellationRequested();
            var header = new byte[FileHeaderBytes + DibV5Bytes];
            WriteBmpHeader(header, header.Length + bitmap.Pixels.Length, header.Length);
            bitmap.DibHeader().CopyTo(header, FileHeaderBytes);
            if (await stream.WriteAsync(header.AsBuffer()).AsTask(token) != header.Length ||
                await stream.WriteAsync(bitmap.Pixels.AsBuffer()).AsTask(token) != bitmap.Pixels.Length)
                throw new InvalidOperationException("剪贴板位图写入不完整。");

            token.ThrowIfCancellationRequested();
            stream.Seek(0);
            // 成功后由引用持有内存流，供剪贴板按需读取。
            return RandomAccessStreamReference.CreateFromStream(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        finally { Array.Clear(bitmap.Pixels); }
    }

    private static async Task<byte[]?> EncodePngAsync(byte[] data, CancellationToken token)
    {
        var bitmap = await DecodeImageAsync(data, token);
        if (bitmap == null) return null;
        try
        {
            // 即便来源是 PNG 也只编码像素，避免同步元数据、文件路径或内存分配的多余字节。
            using var output = new MemoryStream(new byte[ClipboardContent.MaxImageBytes]);
            output.SetLength(0);
            using var stream = output.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                bitmap.Width, bitmap.Height, 96, 96, bitmap.Pixels);
            await encoder.FlushAsync().AsTask(token);
            token.ThrowIfCancellationRequested();
            return output.Length == 0 ? null : output.ToArray();
        }
        catch (Exception error) when (InvalidImage(error)) { return null; }
    }

    private static bool InvalidImage(Exception error) =>
        error is COMException or ArgumentException or InvalidDataException or IOException or NotSupportedException ||
        (uint)error.HResult >> 16 == 0x8898;

    private sealed record ClipboardBitmap(uint Width, uint Height, byte[] Pixels)
    {
        // 顶向下的 BGRA 像素与显式透明度掩码，Windows 可按需合成 CF_DIB 和 CF_BITMAP。
        internal byte[] DibHeader()
        {
            var header = new byte[DibV5Bytes];
            BinaryPrimitives.WriteUInt32LittleEndian(header, DibV5Bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), -(int)Height);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 3); // BI_BITFIELDS
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), Pixels.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), 0x00ff0000);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44), 0x0000ff00);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(48), 0x000000ff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52), 0xff000000);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), 0x73524742); // LCS_sRGB
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(108), 4);
            return header;
        }
    }
}
