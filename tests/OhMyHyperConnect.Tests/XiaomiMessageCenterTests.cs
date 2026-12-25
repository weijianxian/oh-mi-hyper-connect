using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiMessageCenter;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiMessageCenterTests
{
    private const string Phone = "11223344";
    private const string Pc = "A1B2C3D4";
    private const string MiLinkFrame =
        "0804422E0A2C00FF052200020C6E6F746966695F7472616E7308313132323333343401084131423243334434FE1500027B7D";
    private const string MiLinkFrameInLinkMode =
        "0804422E0A2C01FF052200020C6E6F746966695F7472616E7308313132323333343401084131423243334434FE1501027B7D";
    private const string AssistantFrame =
        "0804422E0A2C01FF052200020C617373697374616E7441326108313132323333343401084131423243334434FE1501027B7D";

    [TestMethod]
    public void DiagnosticsDistinguishUnrelatedRecordsFromRejectedNotificationFrames()
    {
        var frame = Convert.FromHexString(MiLinkFrameInLinkMode);
        Assert.IsEmpty(Decode(frame, Phone, "01010101", out var wrongTarget));
        Assert.AreEqual(new DecodeInfo(DecodeResult.Address, 4, 1, 0xfe), wrongTarget);
        Assert.IsEmpty(Decode(Wrap([0, 0x42, 0, 0]), Phone, Pc, out var unknown));
        Assert.AreEqual(new DecodeInfo(DecodeResult.Unknown, 4, 0, 0x42), unknown);
        Assert.IsEmpty(Decode(Wrap([1, 0xfe, 0, 127]), Phone, Pc, out var invalid));
        Assert.AreEqual(DecodeResult.Length, invalid.Result);
        Assert.HasCount(1, Decode(frame, Phone, Pc, out var accepted));
        Assert.AreEqual(DecodeResult.Accepted, accepted.Result);
    }

    [TestMethod]
    [DataRow(Notifications, MiLinkFrame)]
    [DataRow(Assistant, AssistantFrame)]
    public void AddressedMessagesMatchFixedWireVectors(string topic, string hex)
    {
        var frame = Convert.FromHexString(hex);
        CollectionAssert.AreEqual(frame, Publish(topic, 21, Phone, Pc, "{}"u8));
        var record = Decode(frame, Phone, Pc.ToLowerInvariant()).Single();
        Assert.AreEqual(topic, record.Name);
        Assert.AreEqual((byte)5, record.Sequence);
        Assert.AreEqual((byte)(topic == Assistant ? 1 : 0), record.Metadata.Span[0]);
        Assert.IsTrue(record.Data.Span.SequenceEqual("{}"u8));
        Assert.IsEmpty(Decode(frame, Pc, Phone));
        Assert.IsEmpty(Decode(frame, Phone, "A1B2C3D0"));
        Assert.IsEmpty(Decode(frame, "11223340", Pc));
    }

    [TestMethod]
    public void LinkModeAcceptsMiLinkOnlyFromTheCurrentPeerToThisDevice()
    {
        var frame = Convert.FromHexString(MiLinkFrameInLinkMode);
        var record = Decode(frame, Phone, Pc.ToLowerInvariant()).Single();
        Assert.AreEqual(Notifications, record.Name);
        Assert.AreEqual((byte)5, record.Sequence);
        Assert.AreEqual((byte)1, record.Metadata.Span[0]);
        Assert.IsTrue(record.Data.Span.SequenceEqual("{}"u8));
        Assert.IsEmpty(Decode(frame, Phone, "A1B2C3D0"));
        Assert.IsEmpty(Decode(frame, "11223340", Pc));
        Assert.IsEmpty(Decode(frame, Pc, Phone));
        Assert.IsEmpty(Decode(frame, "", ""));
    }

    [TestMethod]
    public void LinkModeFiltersUnaddressedMiLinkAliasesClipboardAndUnknownTopics()
    {
        var raw = Convert.FromHexString(MiLinkFrameInLinkMode)[6..];
        var assistant = Convert.FromHexString(AssistantFrame)[6..];
        // 同一帧中，前一条记录的寻址信息不能授权后续的裸主题。
        byte[] direct = [0xfe, 0xc5, .. "notifi_trans"u8, 2, 123, 125];
        byte[] address = [8, .. "11223344"u8, 1, 8, .. "A1B2C3D4"u8];
        byte[] body = [0xfe, 0x15, 1, 2, 123, 125];
        byte[] nameOnly = [0xff, 5, 15, 0, 2, 12, .. "notifi_trans"u8, .. body];
        byte[] alias = [0xff, 5, 39, 0, 2, 17, .. "NotificationTrans"u8, .. address];
        byte[] unknown = [0xff, 5, 34, 0, 2, 12, .. "Notifi_trans"u8, .. address, .. body];
        byte[] clipboard = [2, 0x25, 10, 0xec, 1, 65];
        byte[] namedClipboard = [0xff, 5, 32, 0, 2, 29, .. "topic.name:universalClipboard"u8,
            0xfe, .. clipboard.AsSpan(1)];
        var mixed = Wrap([.. raw, .. direct, .. nameOnly, .. alias, .. body, .. unknown, .. clipboard,
            .. namedClipboard, .. assistant[1..]]);
        CollectionAssert.AreEqual(new[] { Notifications, Assistant },
            Decode(mixed, Phone, Pc).Select(topic => topic.Name).ToArray());
        Assert.IsEmpty(Decode(Wrap([.. raw, 0xfe, 0xf0]), Phone, Pc));
        var normalAlias = Wrap([0, .. alias, 0xfe, 0x15, 0, 2, 123, 125]);
        Assert.AreEqual(Notifications, Decode(normalAlias, Phone, Pc).Single().Name);
    }

    [TestMethod]
    [DataRow(0, "00")]
    [DataRow(126, "7E")]
    [DataRow(127, "FF00")]
    [DataRow(128, "8001")]
    [DataRow(16383, "FF7F")]
    public void DynamicLengthUsesCompactEncoding(int size, string prefix)
    {
        var frame = Publish(Notifications, 1, Phone, Pc, new byte[size]);
        var raw = MessageCenterNetworkingFrame.Parser.ParseFrom(frame).Body.Raw;
        Assert.IsTrue(raw.Span[41..].StartsWith(Convert.FromHexString(prefix)));
        Assert.AreEqual(size, Decode(frame, Phone, Pc).Single().Data.Length);
    }

    [TestMethod]
    public void ReceiveLimitsAndNoncanonicalLengthsAreCheckedBeforeDispatch()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Publish(Notifications, 1, Phone, Pc, new byte[16384]));
        Assert.Throws<ArgumentException>(() => Publish(Notifications, 1, Phone, "other", []));
        Assert.Throws<ArgumentException>(() => Publish("unknown", 1, Phone, Pc, []));
        byte[] Frame(byte[] prefix, int length) =>
            Wrap([0, 0xfe, 0xc1, .. "notifi_trans"u8, .. prefix, .. new byte[length]]);

        Assert.AreEqual(20480, Decode(Frame([0x80, 0xa0, 1], 20480), Phone, Pc).Single().Data.Length);
        Assert.IsEmpty(Decode(Frame([0x81, 0xa0, 1], 20481), Phone, Pc));
        Assert.IsEmpty(Decode(Frame([0x7f], 127), Phone, Pc));
        Assert.IsEmpty(Decode(Frame([0x81, 0], 1), Phone, Pc));
        Assert.IsEmpty(Decode(Frame([0x80, 0x80, 0], 0), Phone, Pc));
        Assert.IsEmpty(Decode(Frame([0x80, 0x80], 0), Phone, Pc));
    }

    [TestMethod]
    [DataRow(AssistantFrame)]
    [DataRow(MiLinkFrameInLinkMode)]
    public void MismatchedHeaderAndTruncationDoNotFallThroughToAnotherTopic(string hex)
    {
        var frame = Convert.FromHexString(hex);
        var raw = frame[6..];
        foreach (int index in new[] { 0, 2, 3, 5, 6, 19, 28, 29, 39, 40, 41 })
        {
            var changed = raw.ToArray();
            changed[index] ^= 2;
            Assert.IsEmpty(Decode(Wrap(changed), Phone, Pc), $"offset {index}");
        }
        for (int length = 0; length < raw.Length; length++)
            Assert.IsEmpty(Decode(Wrap(raw[..length]), Phone, Pc), $"raw size {length}");
        for (int length = 0; length < frame.Length; length++)
            Assert.IsEmpty(Decode(frame.AsSpan(0, length), Phone, Pc), $"frame size {length}");
    }

    [TestMethod]
    public void StaticAndNamedTopicsShareOneValidatedFrame()
    {
        byte[] clipboard = [2, 0x25, 10, 0xec, 1, 65];
        byte[] direct = [0xfe, 0xc1, .. "notifi_trans"u8, 2, 123, 125];
        byte[] mixed = [0, .. clipboard, 0x42, 0, 0, .. direct];
        var topics = Decode(Wrap(mixed), Phone, Pc);
        Assert.AreEqual("A", XiaomiClipboardProtocol.DecodeAdvertisements(topics).Single().InlineText);
        Assert.AreEqual(Notifications, topics[1].Name);
        Assert.IsEmpty(Decode(Wrap([.. mixed, 0xfe, 0xf0]), Phone, Pc));
        Assert.IsEmpty(Decode(Wrap([.. mixed, 0xff, 0, 0]), Phone, Pc));

        byte[] dynamicClipboard = [0, 0xff, 5, 32, 0, 2, 29, .. "topic.name:universalClipboard"u8,
            0xfe, .. clipboard.AsSpan(1)];
        Assert.AreEqual("A", XiaomiClipboardProtocol.DecodeTopics(Wrap(dynamicClipboard)).Single().InlineText);
    }
}
