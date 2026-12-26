using System.Buffers.Binary;
using System.Text;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiClipboardProtocolTests
{
    [TestMethod]
    public void ChineseTextMatchesMessageCenterTopicTwoVector()
    {
        // 按 HyperClix 37d8b46 (MIT) messages/clipboard 的格式手工构造，序号 5。
        var frame = Convert.FromHexString("0804420E0A0C0002250AEC06E4B8ADE69687");
        CollectionAssert.AreEqual(frame, EncodeTopic(5, ByteString.CopyFromUtf8("中文")));
        Assert.AreEqual(new Advertisement(5, 0, "中文"), DecodeTopics(frame).Single());
    }

    [TestMethod]
    [DataRow(126, "7E", false)]
    [DataRow(127, "FF00", false)]
    [DataRow(128, "8001", false)]
    [DataRow(2047, "FF0F", false)]
    [DataRow(2048, "8010", false)]
    [DataRow(2049, "00", false)]
    [DataRow(20479, "00", false)]
    [DataRow(20480, "00", true)]
    public void PreviewAndAdvancedFlagUseUtf8Bytes(int size, string hexLength, bool advanced)
    {
        var text = "🌏" + new string('a', size - 4);
        var frame = EncodeTopic(126, EncodeText(text)!);
        var raw = MessageCenterNetworkingFrame.Parser.ParseFrom(frame).Body.Raw.ToByteArray();
        Assert.AreEqual((byte)0x2e, raw[2]);
        Assert.AreEqual((byte)(advanced ? 253 : 252), raw[3]);
        Assert.AreEqual((byte)236, raw[4]);
        var length = Convert.FromHexString(hexLength);
        CollectionAssert.AreEqual(length, raw[5..(5 + length.Length)]);
        Assert.HasCount(5 + length.Length + (size <= 2048 ? size : 0), raw);
        var ad = DecodeTopics(frame).Single();
        Assert.AreEqual(size < 2048 ? text : null, ad.InlineText);
    }

    [TestMethod]
    public void DynamicTopicRequiresItsNameAndTheWholeFrame()
    {
        byte[] raw =
        [
            0, 7, 0, 0,
            254, 0x21, 2, 236, 1, 65,
            255, 0, 32, 0, 2, 29, .. "topic.name:universalClipboard"u8,
            254, 0x22, 4, 236, 1, 66,
        ];
        Assert.AreEqual(new Advertisement(2, 0, "B"), DecodeTopics(Wrap(raw)).Single());
        Assert.IsEmpty(DecodeTopics(Wrap(raw[..^1])));
        Assert.IsEmpty(DecodeTopics(Wrap([.. raw, 2, 0x20, 2, 236, 0x80])));
        raw[16] = 0;
        Assert.IsEmpty(DecodeTopics(Wrap(raw)));
        Assert.IsEmpty(DecodeTopics([8, 4, 0x42, 5, 10]));
    }

    [TestMethod]
    public void InvalidOrOversizedTextIsNeverShortenedOrReplaced()
    {
        var limit = new string('汉', 20 * 1024);
        var encoded = EncodeText(limit);
        Assert.IsNotNull(encoded);
        Assert.AreEqual(60 * 1024, encoded.Length);
        Assert.AreEqual(limit, DecodeText(encoded.Span));
        Assert.IsNull(EncodeText(limit + "。"));
        Assert.IsNull(EncodeText("半个代理项\ud800"));
        Assert.IsNull(DecodeText([0xe4, 0xb8]));
        Assert.IsNull(DecodeText("A\0B"u8));
    }

    [TestMethod]
    public void MixedAdvertisementKeepsEachItemsOwnIndex()
    {
        // 文本和 HTML 是两个独立条目时，各按自己的下标拉取。
        var separate = DecodeTopics(MixedTopic(4, TextMime, HtmlMime)).Single();
        Assert.AreEqual(new Advertisement(4, 0, null, 1, null), separate);
        // 组合项则由同一下标同时提供文本和 HTML。
        var both = DecodeTopics(MixedTopic(5, 239)).Single();
        Assert.AreEqual(new Advertisement(5, 0, null, 0, null), both);
        // 顺序相反的独立条目也不能错配下标。
        var reversed = DecodeTopics(MixedTopic(6, HtmlMime, TextMime)).Single();
        Assert.AreEqual(new Advertisement(6, 1, null, 0, null), reversed);
    }

    [TestMethod]
    public void MultiItemPreviewUsesEachTextAndHtmlEntry()
    {
        var frame = MixedTopicWithText(7, [TextMime, HtmlMime], (0, "正文"), (1, "<b>富文本</b>"));
        Assert.AreEqual(new Advertisement(7, 0, "正文", 1, "<b>富文本</b>"),
            DecodeTopics(frame).Single());

        var exactlyFull = MixedTopicWithText(8, [TextMime, PngMime], (0, new string('x', 2040)));
        Assert.AreEqual(new string('x', 2040), DecodeTopics(exactlyFull).Single().InlineText);
    }

    [TestMethod]
    public void MalformedOrOversizedMultiItemPreviewFallsBackToFetchedContent()
    {
        static void AssertMetadataOnly(Advertisement ad)
        {
            Assert.IsNull(ad.InlineText);
            Assert.IsNull(ad.InlineHtml);
            Assert.AreEqual(0, ad.TextIndex);
            Assert.AreEqual(1, ad.HtmlIndex);
        }

        AssertMetadataOnly(DecodeTopics(MixedTopicWithText(9, [TextMime, HtmlMime],
            (0, "a"), (0, "b"))).Single()); // 重复下标
        AssertMetadataOnly(DecodeTopics(MixedTopicWithText(9, [TextMime, HtmlMime],
            (2, "a"))).Single()); // 越界下标
        AssertMetadataOnly(DecodeTopics(MixedTopicWithText(9, [TextMime, HtmlMime],
            (0, "x"), (1, new string('x', 2041)))).Single()); // 超过 2048 字节

        var truncated = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(truncated, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(4), 4);
        truncated[8] = (byte)'a';
        AssertMetadataOnly(DecodeTopics(MixedTopicWithData(9, [TextMime, HtmlMime], truncated)).Single());

        var invalidUtf8 = new byte[9];
        BinaryPrimitives.WriteUInt32LittleEndian(invalidUtf8, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(invalidUtf8.AsSpan(4), 1);
        invalidUtf8[8] = 0xff;
        AssertMetadataOnly(DecodeTopics(MixedTopicWithData(9, [TextMime, HtmlMime], invalidUtf8)).Single());
    }

    [TestMethod]
    public void CacheEvictsByPublicationOrderAndExpiresEvenWithoutNewCopies()
    {
        var clock = new TestClock();
        using var cache = new XiaomiClipboardCache(clock);
        var text = ByteString.CopyFromUtf8("样本");
        var first = cache.Publish(text);
        var second = cache.Publish(text);
        Assert.AreEqual((first + 1) % 127, (int)second);
        cache.Publish(text);
        cache.Publish(text);
        Assert.IsNull(cache.Find(first));
        Assert.IsTrue(cache.ChangeText("样本"));
        clock.Milliseconds = 59_999;
        Assert.AreEqual(text, cache.Find(second));
        Assert.IsFalse(cache.ChangeText("样本"));
        clock.Milliseconds = 60_000;
        Assert.IsNull(cache.Find(second));
        Assert.IsTrue(cache.ChangeText("样本"));
    }

    private static byte[] Wrap(byte[] raw) => new MessageCenterNetworkingFrame
    {
        Kind = 4, Body = new MessageCenterBody { Raw = ByteString.CopyFrom(raw) },
    }.ToByteArray();

    private static byte[] MixedTopic(byte sequence, params byte[] mimes)
    {
        var raw = new byte[5 + mimes.Length];
        raw[1] = 2;
        raw[2] = (byte)((((1 + mimes.Length) << 4) | (sequence & 15)));
        raw[3] = (byte)(sequence << 1);
        mimes.CopyTo(raw, 4);
        return Wrap(raw);
    }

    private static byte[] MixedTopicWithText(byte sequence, byte[] mimes,
        params (uint Index, string Text)[] values)
    {
        var extended = new List<byte>();
        Span<byte> header = stackalloc byte[8];
        foreach (var (index, text) in values)
        {
            var content = Encoding.UTF8.GetBytes(text);
            BinaryPrimitives.WriteUInt32LittleEndian(header, index);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)content.Length);
            extended.AddRange(header.ToArray());
            extended.AddRange(content);
        }
        return MixedTopicWithData(sequence, mimes, extended.ToArray());
    }

    private static byte[] MixedTopicWithData(byte sequence, byte[] mimes, byte[] extended)
    {
        int lengthSize = extended.Length < 127 ? 1 : 2;
        var raw = new byte[4 + mimes.Length + lengthSize + extended.Length];
        raw[0] = 0;
        raw[1] = 2;
        raw[2] = (byte)((((1 + mimes.Length) << 4) | (sequence & 15)));
        raw[3] = (byte)(sequence << 1);
        mimes.CopyTo(raw, 4);
        int offset = 4 + mimes.Length;
        offset += XiaomiMessageCenter.WriteLength(raw.AsSpan(offset), extended.Length);
        extended.CopyTo(raw, offset);
        return Wrap(raw);
    }

    private sealed class TestClock : TimeProvider
    {
        internal long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
