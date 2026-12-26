using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCastUpgradeTests
{
    private static LogicalInner Request() => new()
    {
        Kind = 1,
        ServiceRequest = new ServiceRequest
        {
            Service = "com.xiaomi.mirror:cast", Trust = 16, Medium = 32, Flag = 1
        }
    };

    [TestMethod]
    public void AcceptsDirectCastWithOrWithoutServerQuery()
    {
        var body = Request();
        Assert.IsTrue(XiaomiCastUpgrade.IsDirectRequest(body));
        body.ServiceRequest.Trust = 48;
        body.Upgrade = ByteString.CopyFrom(Convert.FromHexString("08021A0410011801"));
        Assert.IsTrue(XiaomiCastUpgrade.IsDirectRequest(body));

        // xiaomi-interconnect 的 p2p_upgrade_tests.rs 里 sample_server_query，含 5180 MHz 和角色对。
        body.Upgrade = ByteString.CopyFrom(Convert.FromHexString(
            "08021A210A05082010BC281001180120012A12082010201A0C080110051801200130014001"));
        Assert.IsTrue(XiaomiCastUpgrade.IsDirectRequest(body));
    }

    [TestMethod]
    public void RequiresExplicitDirectMediumCastTrustAndFlag()
    {
        var body = Request();
        var request = body.ServiceRequest;
        request.ClearFlag();
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Flag = 0;
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Flag = 2;
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Flag = 1;
        request.ClearMedium();
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Medium = 128 | 32;
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Medium = 32;
        request.Trust = 40;
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
        request.Trust = 16;
        request.Service = "com.xiaomi.mirror:car-cast";
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
    }

    [TestMethod]
    [DataRow("0807")] // 独立 Upgrade
    [DataRow("2200")] // 同时携带 ACK
    [DataRow("4A00")] // 本地 LogicalInner 未声明的 ClientIntroduction
    public void RejectsOtherLogicalCommands(string extra)
    {
        var body = Request();
        body.MergeFrom(Convert.FromHexString(extra));
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
    }

    [TestMethod]
    [DataRow("")]                     // 显式空升级
    [DataRow("0802")]                 // 缺少 ServerQuery
    [DataRow("08021A0210")]           // 正文截断
    [DataRow("08011A021001")]         // 类型不符
    [DataRow("080212001A021001")]     // 混入 ServerAvailable
    [DataRow("08021A0210012200")]     // 混入 ClientIntroduction
    [DataRow("08021A0210012A00")]     // 混入 ClientIntroductionAck
    [DataRow("08021A0210013200")]     // 未知升级指令
    [DataRow("08021A0210011A021801")] // 重复 ServerQuery
    [DataRow("08021A021002")]         // 非法布尔值
    [DataRow("08021A050A03088001")]   // Config 声明 WLAN
    [DataRow("08021A052A03088001")]   // Roles 声明 WLAN
    public void RejectsMalformedAmbiguousOrNonDirectUpgrade(string hex)
    {
        var body = Request();
        body.Upgrade = ByteString.CopyFrom(Convert.FromHexString(hex));
        Assert.IsFalse(XiaomiCastUpgrade.IsDirectRequest(body));
    }

    [TestMethod]
    public void RejectEncodesOnlyTheChannelNotSupportedResponse()
    {
        Assert.AreEqual("08021A0408B49603", Convert.ToHexString(XiaomiCastUpgrade.Reject()));
    }
}
