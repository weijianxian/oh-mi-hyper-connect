// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers;
using System.Buffers.Binary;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>SDK media packets carried by a second KCP conversation.</summary>
internal static class XiaomiLyraMedia
{
    internal static readonly byte[] Magic = [1, 1, 255, 255];

    internal static byte[] Association(uint sdkId)
    {
        var frame = Convert.FromHexString(
            "0101ffff0000002e0000010000000000002400030000000000040000000200030001000000040000000100030002000000040000ff00");
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(26, 4), sdkId);
        return frame;
    }

    internal static byte[] ServerInfo(uint sdkId)
    {
        var values = new byte[24];
        new byte[] { 0, 3, 0, 0, 0, 0, 0, 4 }.CopyTo(values, 0);
        BinaryPrimitives.WriteUInt32BigEndian(values.AsSpan(8, 4), sdkId);
        new byte[] { 0, 3, 0, 1, 0, 0, 0, 4, 0, 0, 255, 0 }
            .CopyTo(values, 12);

        var bodyLength = 10 + values.Length;
        var packet = new byte[8 + bodyLength];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)bodyLength);
        new byte[] { 0, 4, 1, 0, 0, 4 }.CopyTo(packet, 8);
        BinaryPrimitives.WriteUInt32BigEndian(
            packet.AsSpan(14), (uint)values.Length);
        values.CopyTo(packet, 18);
        return packet;
    }

    internal static byte[] ApplicationData(ReadOnlySpan<byte> data)
    {
        var itemLength = 8 + data.Length;
        var bodyLength = 10 + itemLength;
        var packet = new byte[8 + bodyLength];
        Magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)bodyLength);
        new byte[] { 0, 1, 1, 0, 0, 1 }.CopyTo(packet, 8);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(14), (uint)itemLength);
        new byte[] { 0, 5, 0, 0 }.CopyTo(packet, 18);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(22), (uint)data.Length);
        data.CopyTo(packet.AsSpan(26));
        return packet;
    }

    internal static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext)
    {
        var encrypted = XiaomiLyraCrypto.Encrypt(key, plaintext);
        if (encrypted.Length + 8 > ushort.MaxValue)
            throw new InvalidDataException("SDK media packet exceeds the wire limit");
        var packet = new byte[8 + encrypted.Length];
        packet[0] = 0x82;
        packet[1] = 0x58;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[7] = 1;
        encrypted.CopyTo(packet, 8);
        return packet;
    }

    // 分片格式参考 HyperClix 37d8b46，限制参考 mi-hyperconnect-lite b3bfcd0 (MIT) 的 actor/sdk.rs。
    // KCP 已保证按序交付。每个媒体通道独立重组，先验证每一片，再解析完整的 SDK 数据。
    internal sealed class Reader
    {
        private const int MaxFragments = 256; // 每片线长不超过 ushort.MaxValue，总计小于 16 MiB。
        private ArrayBufferWriter<byte>? _pending;
        private int _count;
        private int _next;
        private long _started;

        internal XiaomiSdkPacket? Read(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packet)
        {
            if (packet.StartsWith(Magic))
            {
                var association = Decode(packet);
                if (association.Kind is not (0 or 4))
                    throw new InvalidDataException("设备媒体数据未加密。");
                return association;
            }
            if (packet.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) != packet.Length)
                throw new InvalidDataException("设备媒体分片长度无效。");
            var header = packet[1] & 15;
            if (header < 4 || packet.Length <= header + 28)
                throw new InvalidDataException("设备媒体分片头无效。");
            var index = header == 8 ? BinaryPrimitives.ReadUInt16BigEndian(packet[4..]) : 0;
            var count = header == 8 ? BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) : 1;
            if (count is 0 or > MaxFragments || index >= count)
                throw new InvalidDataException("设备媒体分片编号无效。");

            var piece = XiaomiLyraCrypto.Decrypt(key, packet[header..]);
            if (index == 0)
            {
                // 分片没有消息 ID，新的首片会替代上一条未完成的消息。
                _pending = null;
                if (count == 1) return Decode(piece);
                _pending = new ArrayBufferWriter<byte>(piece.Length);
                _started = Environment.TickCount64;
                _next = 0;
                _count = count;
            }
            if (_pending == null || index != _next || count != _count ||
                Environment.TickCount64 - _started >= 15_000)
                throw new InvalidDataException("设备媒体分片不连续或已超时。");
            _pending.Write(piece);
            if (++_next < count) return null;
            var complete = _pending;
            _pending = null;
            return Decode(complete.WrittenSpan);
        }
    }

    internal static XiaomiSdkPacket Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 18 || !data[..4].SequenceEqual(Magic) ||
            BinaryPrimitives.ReadUInt32BigEndian(data[4..]) != data.Length - 8)
            throw new InvalidDataException("Invalid SDK media packet");
        var kind = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
        var values = new Dictionary<ushort, byte[]>();
        var offset = 18;
        while (offset < data.Length)
        {
            if (offset + 8 > data.Length)
                throw new InvalidDataException("Truncated SDK media TLV");
            var tag = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]);
            offset += 8;
            if (length > int.MaxValue || offset + length > data.Length)
                throw new InvalidDataException("Truncated SDK media value");
            values[tag] = data.Slice(offset, (int)length).ToArray();
            offset += (int)length;
        }
        var id = values.TryGetValue(0, out var idBytes) && idBytes.Length == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(idBytes)
            : 0;
        return new XiaomiSdkPacket(kind, id, values);
    }
}

internal sealed record XiaomiSdkPacket(
    ushort Kind, uint Id, IReadOnlyDictionary<ushort, byte[]> Values);
