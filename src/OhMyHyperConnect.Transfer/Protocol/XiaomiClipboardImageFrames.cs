// SDK FILE 线格式按 xiaomi-interconnect da220f1 channel_rpc/wire_packet.rs
// 及 HyperClix 37d8b46 messages/files.rs 核对。所有多字节字段均为大端。
using System.Buffers.Binary;
using System.Text;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiClipboardImageFrames
{
    internal const int ChunkSize = 64_592;
    internal const uint Accepted = 2;
    internal const uint Completed = 3;
    internal const uint Failed = 4;
    private const ushort Control = 2;
    private const ushort Chunk = 3;
    private const int FrameHeader = 18;
    private const int DetailOffset = FrameHeader + 2 * 12 + 8;

    // 每条通道串行处理一个请求。已知长度的 SDK 文件流使用任务号 0。
    internal static byte[] Offer(int size)
    {
        var name = Encoding.UTF8.GetBytes(ImageName);
        ReadOnlySpan<byte> mime = "image/png"u8;
        var metadataSize = 16 + 3 * 8 + mime.Length + name.Length;
        var frame = ControlFrame(0, 1, 10 + metadataSize);
        var detail = frame.AsSpan(DetailOffset);
        var metadata = Field(detail[2..], 0x100, 0, metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(Field(metadata, 4, 0, 8), size);
        mime.CopyTo(Field(metadata[16..], 5, 1, mime.Length));
        var filenameOffset = 24 + mime.Length;
        name.CopyTo(Field(metadata[filenameOffset..], 5, 2, name.Length));
        Field(metadata[(filenameOffset + 8 + name.Length)..], 5, 3, 0);
        return frame;
    }

    internal static byte[] Event(uint id, uint state)
    {
        var frame = ControlFrame(id, state, 2);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(DetailOffset), ushort.MaxValue);
        return frame;
    }

    internal static byte[] Data(int offset, ReadOnlySpan<byte> data)
    {
        var frame = Frame(Chunk, 48 + data.Length);
        var body = frame.AsSpan(FrameHeader);
        BinaryPrimitives.WriteUInt32BigEndian(Field(body, 3, 0, 4), 0);
        BinaryPrimitives.WriteInt64BigEndian(Field(body[12..], 4, 1, 8), offset);
        BinaryPrimitives.WriteInt32BigEndian(Field(body[28..], 3, 2, 4), data.Length);
        data.CopyTo(Field(body[40..], 5, 3, data.Length));
        return frame;
    }

    private static byte[] ControlFrame(uint id, uint state, int detailSize)
    {
        var frame = Frame(Control, 32 + detailSize);
        var body = frame.AsSpan(FrameHeader);
        BinaryPrimitives.WriteUInt32BigEndian(Field(body, 3, 0, 4), id);
        BinaryPrimitives.WriteUInt32BigEndian(Field(body[12..], 3, 1, 4), state);
        Field(body[24..], 0x101, 2, detailSize);
        return frame;
    }

    private static byte[] Frame(ushort kind, int bodySize)
    {
        var frame = new byte[FrameHeader + bodySize];
        var envelope = Field(frame, 0x101, ushort.MaxValue, frame.Length - 8);
        BinaryPrimitives.WriteUInt16BigEndian(envelope, kind);
        Field(envelope[2..], 0x100, kind, bodySize);
        return frame;
    }

    private static Span<byte> Field(Span<byte> destination, ushort type, ushort tag, int length)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination, type);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], tag);
        BinaryPrimitives.WriteInt32BigEndian(destination[4..], length);
        return destination.Slice(8, length);
    }

    internal static bool IsEvent(XiaomiSdkPacket packet, uint id, uint state) =>
        packet.Kind == Control && packet.Id == id && packet.Values.Count == 3 &&
        packet.Values.TryGetValue(0, out var task) && task.Length == 4 && packet.Values.TryGetValue(1, out var value) &&
        value.Length == 4 && BinaryPrimitives.ReadUInt32BigEndian(value) == state &&
        packet.Values.TryGetValue(2, out var detail) && detail is [0xff, 0xff];

    internal static (int Size, byte Mime, bool Streamed) ReadOffer(XiaomiSdkPacket packet, int listedSize, byte mime)
    {
        if (packet.Kind != Control || packet.Values.Count != 3 || Value(packet, 0).Length != 4 ||
            Value(packet, 1) is not [0, 0, 0, 1]) throw InvalidFrame();
        ReadOnlySpan<byte> detail = Value(packet, 2);
        if (detail.Length < 10 || BinaryPrimitives.ReadUInt16BigEndian(detail) != 0) throw InvalidFrame();
        detail = detail[2..];
        var metadata = ReadField(ref detail, 0x100, 0, 16 + 3 * 8 + 255 + 1024);
        if (!detail.IsEmpty) throw InvalidFrame();
        var length = ReadField(ref metadata, 4, 0, 8);
        if (length.Length != 8) throw InvalidFrame();
        var declared = BinaryPrimitives.ReadInt64BigEndian(length);
        var size = declared == -1 ? listedSize : declared;
        if (size is <= 0 or > ClipboardContent.MaxImageBytes || listedSize != 0 && listedSize != size)
            throw InvalidFrame();
        var type = ReadField(ref metadata, 5, 1, 255);
        var name = ReadField(ref metadata, 5, 2, 1024);
        ReadField(ref metadata, 5, 3, 0);
        if (!metadata.IsEmpty || !name.IsEmpty && DecodeText(name) == null) throw InvalidFrame();
        if (mime is UniversalBmpMime or MsBmpMime) mime = BmpMime;
        if (!type.IsEmpty)
        {
            var offered = DecodeText(type)?.ToLowerInvariant() switch
            {
                "image/png" => PngMime,
                "image/jpeg" or "image/jpg" or "image/pjpeg" => JpegMime,
                "image/bmp" or "image/universal-bmp" or "image/x-ms-bmp" => BmpMime,
                "image/*" => AnyImageMime,
                _ => throw InvalidFrame()
            };
            if (mime == AnyImageMime) mime = offered;
            else if (offered != AnyImageMime && offered != mime) throw InvalidFrame();
        }
        return ((int)size, mime, declared == -1);
    }

    internal static (long Offset, byte[] Data) ReadChunk(XiaomiSdkPacket packet, uint id)
    {
        if (packet.Kind != Chunk || packet.Id != id || packet.Values.Count != 4 ||
            Value(packet, 0).Length != 4) throw InvalidFrame();
        var offset = Value(packet, 1);
        var length = Value(packet, 2);
        var data = Value(packet, 3);
        if (offset.Length != 8 || length.Length != 4 || data.Length > ChunkSize ||
            BinaryPrimitives.ReadInt32BigEndian(length) != data.Length) throw InvalidFrame();
        return (BinaryPrimitives.ReadInt64BigEndian(offset), data);
    }

    private static byte[] Value(XiaomiSdkPacket packet, ushort tag) =>
        packet.Values.TryGetValue(tag, out var data) ? data : throw InvalidFrame();

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> body, ushort type, ushort tag, int limit)
    {
        if (body.Length < 8 || BinaryPrimitives.ReadUInt16BigEndian(body) != type ||
            BinaryPrimitives.ReadUInt16BigEndian(body[2..]) != tag) throw InvalidFrame();
        int length = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
        if (length < 0 || length > limit || length > body.Length - 8) throw InvalidFrame();
        var field = body.Slice(8, length);
        body = body[(8 + length)..];
        return field;
    }

    private static InvalidDataException InvalidFrame() => new("剪贴板图片数据帧无效。");
}
