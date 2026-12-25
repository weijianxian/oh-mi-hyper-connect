using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiNotificationRpcTests
{
    [TestMethod]
    public void RevocationCallbackMatchesReferenceMethodAndParameterForms()
    {
        foreach (var payload in new[]
        {
            """{"jsonrpc":"2.0","id":7,"method":"SUBSCRIBECALLBACK@1.onresult","params":{"code":-2,"result":[]}}""",
            """{"jsonrpc":"2.0","id":8,"method":"fixture.subscribeCallback@v2.onResult","params":[-1,[]]}""",
            """{"jsonrpc":"2.0","id":9,"method":"subscribeCallback.onResult","params":[{"code":-2,"result":[]}]}""",
            """{"jsonrpc":"2.0","id":10,"method":"subscribeCallback.onResult","params":[{"code":-1,"result":[]},"ignored"]}"""
        })
        {
            var message = Read(payload);
            Assert.IsTrue(message is { Packet: not null, Revoked: true, RequestId: not null });
            using var document = JsonDocument.Parse(message.Value.Packet!.Data);
            Assert.AreEqual("sub_callback", document.RootElement.GetProperty("className").GetString());
            Assert.AreEqual("result", document.RootElement.GetProperty("methodName").GetString());
            Assert.IsTrue(document.RootElement.GetProperty("data").GetProperty("code").GetInt32() is -1 or -2);
        }
    }

    [TestMethod]
    public void JsonRpcRequestIsAcknowledgedWithoutDeliveringOrRevokingByDefault()
    {
        var message = Read("""{"jsonrpc":"2.0","id":11,"method":"fixture.onResult"}""");
        Assert.IsTrue(message is { Packet: null, Revoked: false, RequestId: 11 });

        var success = Read("""
            {"jsonrpc":"2.0","id":12,"method":"subscribeCallback.onResult",
             "params":{"code":1,"result":[{"appInfo":{"packageName":"test.chat"},"resultCode":1}]}}
            """);
        Assert.IsTrue(success is { Packet: null, Revoked: false, RequestId: 12 });
    }

    [TestMethod]
    public void RevocationStillAppliesWhenIdIsNotAnInteger()
    {
        var message = Read("""
            {"jsonrpc":"2.0","id":"callback","method":"subscribeCallback.onResult",
             "params":{"code":-1,"result":[]}}
            """);
        Assert.IsTrue(message is { Packet: not null, Revoked: true, RequestId: null });
    }

    [TestMethod]
    public void ReplyIsAJsonRpcNullResult()
    {
        using var document = JsonDocument.Parse(XiaomiNotificationRpc.Reply(42));
        Assert.AreEqual("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
        Assert.AreEqual(42, document.RootElement.GetProperty("id").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, document.RootElement.GetProperty("result").ValueKind);
    }

    private static XiaomiNotificationRpc.Message? Read(string payload, bool hasUnsubscribe = false) =>
        XiaomiNotificationRpc.Read(Encoding.UTF8.GetBytes(payload), hasUnsubscribe);
}
