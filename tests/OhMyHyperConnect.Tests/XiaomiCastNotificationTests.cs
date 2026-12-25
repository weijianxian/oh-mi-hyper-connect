using Google.Protobuf;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCastNotificationTests
{
    // 合成的 type 10 正文，字段 1 为 test.chat~-12。固定字节不依赖本项目的 proto 生成器。
    private const string Id = "0A0D746573742E636861747E2D3132";

    [TestMethod]
    public void ReadsAndroidTextAndSkipsIconsAppNameAndButtons()
    {
        var payload = Convert.FromHexString(Id +
            "1203FF00FF1A044368617420012A0100" +
            "3206E6A087E9A2983A07E4B8ADF09F918B" +
            "4A02FF0052046C6F6E676A060A0131120132");
        var result = XiaomiCastNotification.Read(payload, ["test.mail", "test.chat"]);
        Assert.IsNotNull(result);
        Assert.AreEqual(("test.chat", "标题", "中👋"), (result.PackageName, result.Title, result.Content));
        Assert.AreEqual(XiaomiNotificationProtocol.Create("test.chat", "-12", "", "更新")?.Tag, result.Tag);
    }

    [TestMethod]
    [DataRow("320141", "A", "")]
    [DataRow("3A01205203616263", "", "abc")]
    [DataRow("5A01415A005A0142", "", "A\nB")]
    [DataRow("62030A014162090A01421201311A01436200", "", "B")]
    public void ReadsTitleAndFallsBackToExpandedTextLinesOrLastMessage(string fields, string title, string content)
    {
        var result = XiaomiCastNotification.Read(Convert.FromHexString(Id + fields), ["test.chat"]);
        Assert.IsNotNull(result);
        Assert.AreEqual((title, content), (result.Title, result.Content));
    }

    [TestMethod]
    [DataRow("-2147483648")]
    [DataRow("0")]
    [DataRow("2147483647")]
    public void UpdatesKeepTheSignedIdWithinTheirPackage(string number)
    {
        var payload = new ProtoNotification { Id = $"test.chat~{number}", Text = ByteString.CopyFromUtf8("原文") };
        string? Tag() => XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat", "test.mail"])?.Tag;
        var original = Tag();
        Assert.IsNotNull(original);
        payload.Text = ByteString.CopyFromUtf8("更新");
        Assert.AreEqual(original, Tag());
        payload.Id = $"test.mail~{number}";
        var other = Tag();
        Assert.IsNotNull(other);
        Assert.AreNotEqual(original, other);
    }

    [TestMethod]
    public void RequiresAnExactSelectedPackageAndOneCanonicalAndroidId()
    {
        var valid = Convert.FromHexString(Id + "3A0141");
        Assert.IsNull(XiaomiCastNotification.Read(valid, []));
        Assert.IsNull(XiaomiCastNotification.Read(valid, ["test.Chat", "test.chat.extra", "test.cha"]));
        Assert.IsNull(XiaomiCastNotification.Read(valid, ["test.chat", "invalid"]));
        Assert.IsNull(XiaomiCastNotification.Read([], ["test.chat"]));
        Assert.IsNull(XiaomiCastNotification.Read([0x3a, 0x01, 0x41], ["test.chat"]));
        var payload = new ProtoNotification { Text = ByteString.CopyFromUtf8("正文") };
        foreach (var id in new[]
        {
            "", "~1", "test.chat", "test.chat~", "test.chat~1~2", "test.chat~ 1", "test.chat~1 ",
            "test.chat~+1", "test.chat~-0", "test.chat~01", "test.chat~1\0", "test.chat~1.5",
            "test.chat~2147483648", "test.chat~-2147483649", "test.Chat~1", "test.chat.extra~1"
        })
        {
            payload.Id = id;
            Assert.IsNull(XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat"]), id);
        }
        payload.Id = "test.mail~1";
        Assert.IsNull(XiaomiCastNotification.Read([.. payload.ToByteArray(), .. valid], ["test.chat"]));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("1A04436861746A060A0131120132")]
    [DataRow("3201203A010A")]
    [DataRow("3201FF3A0141")]
    [DataRow("3A02C080")]
    [DataRow("3A020041")]
    [DataRow("3A014162030A01FF")]
    [DataRow("3A014162020A01")]
    [DataRow("3A0141528001")]
    [DataRow("3201413801")]
    [DataRow("3A014100")]
    [DataRow("3A01410C")]
    [DataRow("3A01418080808080808080808080")]
    public void IgnoresEmptyMalformedOrInvalidUtf8Payloads(string fields) =>
        Assert.IsNull(XiaomiCastNotification.Read(Convert.FromHexString(Id + fields), ["test.chat"]));

    [TestMethod]
    public void BoundsPayloadTextRepeatedItemsAndNestedGroups()
    {
        var valid = Convert.FromHexString(Id + "3A0141");
        // 字段 2 是图标，长度 0x100000，整帧超限但仍是合法 protobuf。
        Assert.IsNull(XiaomiCastNotification.Read([.. valid, 0x12, 0x80, 0x80, 0x40, .. new byte[1024 * 1024]],
            ["test.chat"]));
        var payload = new ProtoNotification { Id = "test.chat~1", Text = ByteString.CopyFromUtf8(new string('x', 65_537)) };
        Assert.IsNull(XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat"]));
        payload.ClearText();
        var line = ByteString.CopyFromUtf8(new string('x', 32_768));
        payload.Lines.Add(line);
        Assert.IsNotNull(XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat"]));
        payload.Lines.Add(line);
        Assert.IsNull(XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat"]));
        payload.Lines.Clear();
        payload.Text = ByteString.CopyFromUtf8("正文");
        payload.Messages.Add(Enumerable.Repeat(new ProtoNotification.Types.Message(), 256));
        Assert.IsNull(XiaomiCastNotification.Read(payload.ToByteArray(), ["test.chat"]));

        // 字段 12 的子消息内嵌 12 层未知 group，起止标记成对，单靠长度检查无法过滤。
        byte[] nested = [.. valid, 0x62, 24, .. Enumerable.Repeat((byte)0x23, 12), .. Enumerable.Repeat((byte)0x24, 12)];
        Assert.IsNull(XiaomiCastNotification.Read(nested, ["test.chat"]));
    }
}
