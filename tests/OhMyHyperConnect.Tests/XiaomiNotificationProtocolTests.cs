using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiNotificationProtocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiNotificationProtocolTests
{
    private const string Peer = "1122334400000000000000000000000000000000000000000000000000000000";
    private const string Local = "A1B2C3D400000000000000000000000000000000000000000000000000000000";
    private static readonly HashSet<string> AcceptedApps = new(StringComparer.Ordinal) { "test.chat" };

    [TestMethod]
    public void SubscriptionRequiresMatchingPerApplicationSuccess()
    {
        var response = JsonSerializer.Deserialize<JsonElement>("""
            {"code":1,"result":[
              {"appInfo":{"packageName":"test.unknown"},"resultCode":1},
              {"appInfo":{"packageName":"test.chat"},"resultCode":1},
              {"appInfo":{"packageName":"test.mail"},"resultCode":1},
              {"appInfo":{"packageName":"test.chat"},"resultCode":-1},
              {"appInfo":{"packageName":"test.missing"},"resultCode":-20001},
              {"packageName":"test.other","resultCode":1}
            ]}
            """);
        var accepted = Accepted(response, ["test.chat", "test.mail", "test.missing", "test.other"]);
        Assert.AreEqual("test.mail", accepted.Single());
        Assert.IsEmpty(Accepted(JsonSerializer.SerializeToElement(new { code = -1, result = response.GetProperty("result") }),
            ["test.mail"]));
    }

    [TestMethod]
    public void OnlyUniqueNumericMissingResultsCountForRequestedApps()
    {
        var response = JsonSerializer.Deserialize<JsonElement>("""
            {"code":1,"result":[
              {"appInfo":{"packageName":"test.missing"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.other"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.duplicate"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.duplicate"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.conflict"},"resultCode":1},
              {"appInfo":{"packageName":"test.conflict"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.incomplete"},"resultCode":-20001},
              {"appInfo":{"packageName":"test.incomplete"}},
              {"appInfo":{"packageName":"test.invalid"},"resultCode":"-20001"},
              {"appInfo":{"packageName":"test.unknown"},"resultCode":-20002}
            ]}
            """);
        string[] requested = ["test.missing", "test.duplicate", "test.conflict", "test.incomplete",
            "test.invalid", "test.unknown", "test.omitted"];
        Assert.IsEmpty(Accepted(response, requested, out var rejected, out var missing));
        Assert.AreEqual("test.missing", missing.Single());
        CollectionAssert.AreEquivalent(requested[..^1], rejected);

        var failed = JsonSerializer.SerializeToElement(new { code = -1, result = response.GetProperty("result") });
        Assert.IsEmpty(Accepted(failed, requested, out _, out var ignored));
        Assert.IsEmpty(ignored);
    }

    [TestMethod]
    public void OnlyAResultForTheCurrentBatchCanFinishItEvenWhenRejected()
    {
        var response = JsonSerializer.Deserialize<JsonElement>("""
            {"code":1,"result":[{"appInfo":{"packageName":"test.missing"},"resultCode":-20001}]}
            """);
        Assert.IsEmpty(Accepted(response, ["test.mail"], out var stale));
        Assert.IsEmpty(stale);
        Assert.IsEmpty(Accepted(response, ["test.missing"], out var rejected));
        Assert.AreEqual("test.missing", rejected.Single());
    }

    [TestMethod]
    public void InvalidOrIncompleteKeyMaterialIsRejected()
    {
        foreach (string invalid in new[] { "", "invalid", new string('z', 64),
            Convert.ToBase64String(new byte[16]), Convert.ToBase64String(new byte[33]) })
            Assert.IsNull(ReadKey(JsonSerializer.SerializeToElement(new { encryptionKey = invalid })));
        Assert.IsNull(ReadKey(JsonSerializer.SerializeToElement(new { encryptionKey = 123 })));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void EncryptedFieldsAreAuthenticatedAndMayCoexistWithPlainText(bool hex)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var encryptionKey = hex ? Convert.ToHexString(bytes) : Convert.ToBase64String(bytes);
        using var key = ReadKey(JsonSerializer.SerializeToElement(new { encryptionKey }));
        Assert.IsNotNull(key);
        var packet = XiaomiLyraCrypto.Encrypt(bytes, "仅供本地验证"u8);
        var encoded = Convert.ToBase64String(packet);
        var message = new
        {
            packageName = "test.chat", notificationKey = "tag", title = "聊天", content = encoded,
            senderDeviceId = Base64Url.EncodeToString(Convert.FromHexString(Peer)), targetDeviceId = "a1b2c3d4"
        };
        var shown = ReadPost(JsonSerializer.SerializeToElement(message), key, AcceptedApps, Peer, Local);
        Assert.IsNotNull(shown);
        Assert.AreEqual(("聊天", "仅供本地验证"), (shown.Title, shown.Content));
        var update = ReadPost(JsonSerializer.SerializeToElement(message with { title = encoded, content = "更新" }),
            key, AcceptedApps, Peer, Local);
        Assert.IsNotNull(update);
        Assert.AreEqual(("仅供本地验证", "更新", shown.Tag), (update.Title, update.Content, update.Tag));
        packet[^1] ^= 1;
        var invalid = message with { content = Convert.ToBase64String(packet) };
        Assert.IsNull(ReadPost(JsonSerializer.SerializeToElement(invalid), key, AcceptedApps, Peer, Local));
        var malformed = message with { title = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(bytes, [0xff])) };
        Assert.IsNull(ReadPost(JsonSerializer.SerializeToElement(malformed), key, AcceptedApps, Peer, Local));
    }

    [TestMethod]
    public void PostRequiresSelectedAppAndMatchingDeviceIdentifiers()
    {
        using var key = new AesGcm(new byte[32], 16);
        var message = new
        {
            notificationId = -1, title = "示例", packageName = "test.chat",
            senderDeviceId = Peer, targetDeviceId = Local
        };
        Assert.IsNotNull(ReadPost(JsonSerializer.SerializeToElement(message), key, AcceptedApps, Peer, Local));
        foreach (object bad in new object[]
        {
            message with { senderDeviceId = Local },
            message with { senderDeviceId = "11223345" },
            message with { targetDeviceId = "123" },
            message with { targetDeviceId = Peer },
            message with { packageName = "test.Chat" },
            message with { title = " " },
            new { packageName = "test.chat", title = "没有标识" },
            new { packageName = "test.chat", notificationId = 2, title = 1, content = "无效标题" },
            new { packageName = "test.chat", notificationId = 2, title = "无效来源", senderDeviceId = 5 }
        })
            Assert.IsNull(ReadPost(JsonSerializer.SerializeToElement(bad), key, AcceptedApps, Peer, Local));
    }
}
