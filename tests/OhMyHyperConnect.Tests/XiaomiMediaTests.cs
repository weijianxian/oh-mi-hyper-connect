using System.Buffers.Binary;
using System.Security.Cryptography;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiMediaTests
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    [TestMethod]
    public void ReassemblesAuthenticatedFragmentsAndIsolatesChannels()
    {
        var receiver = new XiaomiLyraMedia.Reader();
        var other = new XiaomiLyraMedia.Reader();
        var data = RandomNumberGenerator.GetBytes(60 * 1024);
        var frame = XiaomiLyraMedia.ApplicationData(data);
        Assert.IsNull(receiver.Read(_key, Piece(frame.AsSpan(0, 3), 0, 3)));
        Assert.IsNull(receiver.Read(_key, Piece(frame.AsSpan(3, 32768), 1, 3)));
        var last = Piece(frame.AsSpan(32771), 2, 3);
        Assert.Throws<InvalidDataException>(() => other.Read(_key, last));
        CollectionAssert.AreEqual(data, receiver.Read(_key, last)!.Values[0]);
        CollectionAssert.AreEqual(data, receiver.Read(_key, Piece(frame, 0, 1))!.Values[0]);
    }

    [TestMethod]
    public void NewFirstFragmentReplacesAnIncompleteMessage()
    {
        var reader = new XiaomiLyraMedia.Reader();
        Assert.IsNull(reader.Read(_key, Piece([1, 2], 0, 2)));
        var frame = XiaomiLyraMedia.ApplicationData("新的消息"u8);
        Assert.IsNull(reader.Read(_key, Piece(frame.AsSpan(0, 19), 0, 2)));
        var packet = reader.Read(_key, Piece(frame.AsSpan(19), 1, 2));
        CollectionAssert.AreEqual("新的消息"u8.ToArray(), packet!.Values[0]);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(0, 257)]
    [DataRow(2, 3)]
    [DataRow(1, 2)]
    [DataRow(3, 3)]
    public void RejectsInvalidFragmentSequence(int index, int count)
    {
        var reader = new XiaomiLyraMedia.Reader();
        Assert.IsNull(reader.Read(_key, Piece([1], 0, 3)));
        Assert.Throws<InvalidDataException>(() => reader.Read(_key, Piece([2], (ushort)index, (ushort)count)));
    }

    [TestMethod]
    public void RequiresAuthenticatedPayloadAndMatchingLengths()
    {
        var reader = new XiaomiLyraMedia.Reader();
        Assert.AreEqual(83u, reader.Read(_key, XiaomiLyraMedia.Association(83))!.Id);
        var frame = XiaomiLyraMedia.ApplicationData([1]);
        Assert.Throws<InvalidDataException>(() => reader.Read(_key, frame));
        var piece = Piece(frame, 0, 1);
        Assert.Throws<InvalidDataException>(() => reader.Read(_key, piece[..^1]));
        piece[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => reader.Read(_key, piece));
        frame[7]++;
        Assert.Throws<InvalidDataException>(() => reader.Read(_key, Piece(frame, 0, 1)));
    }

    [TestMethod]
    public void LegacyRemoteFileEndAcceptsOnlyASmallAuthenticatedSingleFrame()
    {
        var reader = new XiaomiLyraMedia.Reader();
        Assert.Throws<InvalidDataException>(() =>
            reader.Read(_key, Piece([1, 2, 3], 0, 1)));

        var packet = reader.Read(_key, Piece([1, 2, 3], 0, 1), true, out bool legacyEnd);
        Assert.IsNull(packet);
        Assert.IsTrue(legacyEnd);

        var large = RandomNumberGenerator.GetBytes(101);
        Assert.Throws<InvalidDataException>(() =>
            reader.Read(_key, Piece(large, 0, 1), true, out _));
        Assert.IsNull(reader.Read(_key, Piece([1, 2, 3], 0, 2), true, out bool fragmentedEnd));
        Assert.IsFalse(fragmentedEnd);

        var valid = XiaomiLyraMedia.ApplicationData("数据"u8);
        Assert.IsNotNull(reader.Read(_key, Piece(valid, 0, 1), true, out bool validEnd));
        Assert.IsFalse(validEnd);
    }

    [TestMethod]
    public void RemoteFileCompletionTerminalKeepsItsPacketIdInLegacyReadMode()
    {
        var reader = new XiaomiLyraMedia.Reader();
        var state = XiaomiClipboardImageFrames.Event(7, XiaomiClipboardImageFrames.Completed);

        var completed = reader.Read(_key, XiaomiLyraMedia.Encrypt(_key, state), true, out bool legacyEnd);
        Assert.IsNotNull(completed);
        Assert.AreEqual((ushort)2, completed.Kind);
        Assert.AreEqual(7u, completed.Id);
        Assert.IsFalse(legacyEnd);
    }

    private byte[] Piece(ReadOnlySpan<byte> data, ushort index, ushort count)
    {
        var packet = XiaomiLyraMedia.Encrypt(_key, data);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), index);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), count);
        return packet;
    }
}
