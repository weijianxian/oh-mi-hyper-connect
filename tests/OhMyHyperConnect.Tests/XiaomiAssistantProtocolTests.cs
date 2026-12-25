using System.Text.Json;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiAssistantProtocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiAssistantProtocolTests
{
    private const string Phone = "v1:0:phone_example";
    private const string Pc = "v1:4:pc_example";
    private const string Peer = "11223344";
    private const string Sample = """
        {
          "linkType":"a2a-task","mid":"ABC123-1","fromDevice":"v1:0:phone_example",
          "fromContinuityDevice":"11223344","toDevices":["v1:4:pc_example"],
          "envelope":{
            "jsonrpc":"2.0","id":1,"method":"rpc/call",
            "params":{
              "kind":"message","messageId":"synthetic-1","role":"agent",
              "parts":[{"kind":"text","text":"摘要不能代替正文"}],
              "rpccallMethod":"notif.forward",
              "rpccallParams":{
                "sourceDeviceId":"v1:0:phone_example","sourceDeviceName":"测试手机",
                "ruleId":"local-rule","forwardId":"nf_fwd_example",
                "notification":{
                  "packageName":"test.chat","title":"标题","content":"问候 👋",
                  "notificationKey":"synthetic-key","notificationId":-12,"notificationTag":"group",
                  "timestamp":12345,"postTime":12344,"importance":4,"enableFloat":true,
                  "subScreenEnabled":false,"verifyCode":"ignored"
                }
              },
              "metadata":{}
            }
          }
        }
        """;

    [TestMethod]
    public void MapsOnlyAnUnambiguousPhoneFromTheAuthenticatedServiceList()
    {
        var expected = Convert.FromHexString("011276313A303A70686F6E655F6578616D706C65");
        CollectionAssert.AreEqual(expected, ServiceData(Phone));
        var device = new NetworkDevice { ShortId = Peer };
        string? Resolve() => PhoneId(device, Peer.PadRight(64, '0'));
        var entry = new DeviceService { App = "com.miui.voiceassist", Name = "assistantA2a", Status = 1 };
        device.Services.Add(entry);
        foreach (byte[] invalid in new byte[][]
        {
            [], [1], [1, 0], [1, 1, 0xff], expected[..^1], [.. expected, 2], [.. expected, .. expected],
            [.. new byte[64], .. expected], ServiceData("v1:1:pad"), ServiceData("v1:4:pc"), ServiceData("v1:0:x/y")
        })
        {
            entry.Data = ByteString.CopyFrom(invalid);
            Assert.IsNull(Resolve());
        }
        entry.Data = ByteString.CopyFrom([3, 1, 9, .. expected]);
        Assert.AreEqual(Phone, Resolve());
        device.Services.Add(new DeviceService
        {
            App = "com.aios.osbot", Name = "assistantA2a", Status = 1,
            Data = ByteString.CopyFrom(ServiceData("v1:0:other"))
        });
        Assert.IsNull(Resolve());
        device.Services.RemoveAt(1);
        entry.Status = 0;
        Assert.IsNull(Resolve());
        entry.Status = 1;
        entry.App = "unrelated";
        Assert.IsNull(Resolve());
        entry.App = "com.aios.osbot";
        Assert.AreEqual(Phone, Resolve());
        device.ShortId = "12345678";
        Assert.IsNull(Resolve());
    }

    [TestMethod]
    public void DeviceChangeReportsOnlyAnonymousCandidateCounts()
    {
        // 合成变更，5 仅为未知类型。外层 7 → 设备 4 → 服务 14，带独立的外层和设备身份。
        byte[] wire =
        [
            0x08, 3, 0x3a, 75, 0x08, 5, 0x1a, 8, .. "11223344"u8,
            0x22, 61, 0x10, 1, 0x40, 11, 0x72, 44,
            0x0a, 12, .. "assistantA2a"u8, 0x12, 14, .. "com.aios.osbot"u8,
            0x1a, 10, 1, 8, .. "v1:0:abc"u8, 0x20, 1, 0xba, 1, 8, .. "11223344"u8
        ];
        var frame = NetworkingEnvelope.Parser.ParseFrom(wire);
        var change = NetworkingDeviceChange.Parser.ParseFrom(frame.Change);
        string? Describe()
        {
            frame.Change = change.ToByteString();
            return DescribeAdvertisement(frame, Peer.PadRight(64, '0'), 1, "account");
        }

        Assert.AreEqual("kind=3 change=5 version=present named=1 known=1 active=1 implicit=0 maxBytes=10 address=candidate",
            Describe());
        change.DeviceId = ByteString.CopyFromUtf8("55667788");
        Assert.AreEqual("kind=3 peer=mismatch", Describe());
        change.DeviceId = ByteString.CopyFromUtf8(Peer);
        change.Device.AccountId = ByteString.CopyFromUtf8("other");
        Assert.AreEqual("kind=3 change=5 peer=mismatch", Describe());
        change.Device.AccountId = ByteString.CopyFromUtf8("account");
        change.Device.DeviceType = 2;
        Assert.AreEqual("kind=3 change=5 peer=mismatch", Describe());
        change.Device.DeviceType = 1;
        change.Device.FullId = ByteString.CopyFromUtf8(Peer.PadRight(64, '1'));
        Assert.AreEqual("kind=3 change=5 peer=mismatch", Describe());
        change.Device.ClearFullId();
        change.Device.ClearShortId();
        Assert.AreEqual("kind=3 change=5 peer=missing", Describe());
        change.ChangeType = 7;
        change.Device.ShortId = "55667788";
        Assert.AreEqual("kind=3 change=7 peer=mismatch", Describe());
        change.Device.ShortId = Peer;
        Assert.AreEqual("kind=3 change=7 offline", Describe());
        change.ChangeType = 4;
        Assert.IsNull(Describe());
        change.ClearChangeType();
        Assert.IsNull(Describe());
    }

    [TestMethod]
    public void AssistantDiagnosticsRejectBrokenChangesAndDistinguishServiceFailures()
    {
        var frame = new NetworkingEnvelope { Kind = 3, Change = ByteString.CopyFrom([0x22, 2, 0x10]) };
        string? Describe() => DescribeAdvertisement(frame, Peer.PadRight(64, '0'), 1, "account");
        Assert.AreEqual("kind=3 malformed", Describe());
        frame.Change = ByteString.CopyFrom(new byte[65536]);
        Assert.IsNull(Describe());
        var device = new NetworkDevice { ShortId = Peer };
        frame.Sync = new NetworkingSyncBody { Version = 1, Device = device };
        frame.Kind = 1;
        Assert.IsNull(Describe());
        frame.ClearChange();
        var service = new DeviceService { Name = "assistantA2a", App = "unexpected", Status = 1 };
        device.Services.Add(service);
        Assert.AreEqual("kind=1 version=missing named=1 known=0 active=0 implicit=0 maxBytes=0 address=none", Describe());
        service.App = Package;
        service.Status = 0;
        device.ServiceVersion = 0;
        Assert.AreEqual("kind=1 version=zero named=1 known=1 active=0 implicit=0 maxBytes=0 address=none", Describe());
        service.ClearStatus();
        device.ServiceVersion = ulong.MaxValue;
        Assert.AreEqual("kind=1 version=invalid named=1 known=1 active=0 implicit=1 maxBytes=0 address=missingSuid", Describe());
        service.Data = ByteString.CopyFrom([1, 2, 3]);
        StringAssert.Contains(Describe()!, "address=malformedTlv");
        service.Data = ByteString.CopyFrom([1]);
        StringAssert.Contains(Describe()!, "address=legacyPlaceholder");
        Assert.IsNull(PhoneId(device, Peer.PadRight(64, '0')));
        service.Data = ByteString.CopyFrom([2]);
        StringAssert.Contains(Describe()!, "address=malformedTlv");
        service.Data = ByteString.CopyFrom(ServiceData(Pc));
        StringAssert.Contains(Describe()!, "address=invalidSuid");
        service.Data = ByteString.CopyFrom(ServiceData(Phone));
        var other = service.Clone();
        other.Data = ByteString.CopyFrom(ServiceData("v1:0:other"));
        device.Services.Add(other);
        frame.Sync = null;
        frame.Kind = 2;
        frame.Reply = new NetworkingReplyBody { Version = 1, Device = device, Status = 1 };
        Assert.IsNull(Describe());
        frame.Reply.Status = 0;
        StringAssert.Contains(Describe()!, "address=conflict");
    }

    [TestMethod]
    public void BothEnvelopeFormsUseStructuredFieldsAndAStableApplicationTag()
    {
        var notification = Read(Sample);
        Assert.IsNotNull(notification);
        Assert.AreEqual(("test.chat", "标题", "问候 👋"),
            (notification.PackageName, notification.Title, notification.Content));
        Assert.AreEqual(16, notification.Tag.Length);
        var envelope = JsonSerializer.Deserialize<JsonElement>(Sample).GetProperty("envelope").GetRawText();
        var nested = Sample.Replace(envelope, JsonSerializer.Serialize(envelope));
        Assert.AreEqual(notification.Tag, Read(nested)?.Tag);
        Assert.AreEqual(notification.Tag, Read(Sample.Replace("ABC123-1", "next").Replace("问候", "更新"))?.Tag);
        Assert.AreNotEqual(notification.Tag, Read(Sample.Replace("group", "new-group"))?.Tag);
        Assert.AreNotEqual(notification.Tag, Read(Sample.Replace("-12", "13"))?.Tag);
    }

    [TestMethod]
    [DataRow("a2a-task", "unrelated")]
    [DataRow("\"fromDevice\":\"v1:0:phone_example\"", "\"fromDevice\":\"v1:0:other\"")]
    [DataRow("\"sourceDeviceId\":\"v1:0:phone_example\"", "\"sourceDeviceId\":\"v1:0:other\"")]
    [DataRow("11223344", "12345678")]
    [DataRow("v1:4:pc_example", "v1:4:other")]
    [DataRow("test.chat", "test.mail")]
    [DataRow("notif.forward", "notif.click")]
    [DataRow("rpc/call", "rpc/synccall")]
    [DataRow("2.0", "1.0")]
    public void RejectsWrongRouteSenderTargetOrMethod(string from, string to) =>
        Assert.IsNull(Read(Sample.Replace(from, to)));

    [TestMethod]
    public void PermissionHintIsNotAForwardOrAnAuthorization()
    {
        var hint = Sample.Replace("notif.forward", "notif.forward.permissionHint");
        Assert.IsNull(Read(hint, out var permission));
        Assert.IsTrue(permission);
        Assert.IsNull(Read(hint.Replace("v1:4:pc_example", "v1:4:other"), out permission));
        Assert.IsFalse(permission);
    }

    private static PhoneNotification? Read(string json) => Read(json, out _);

    private static PhoneNotification? Read(string json, out bool permission)
    {
        using var document = JsonDocument.Parse(json, XiaomiNotificationProtocol.JsonOptions);
        return ReadForward(document.RootElement, Phone, Peer, Pc, ["test.chat"], out permission);
    }
}
