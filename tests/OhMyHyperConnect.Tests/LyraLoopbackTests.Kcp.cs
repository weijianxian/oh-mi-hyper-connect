using System.Net;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task KcpCancelledReceiveAllowsImmediateReuse(bool clientReceives)
    {
        var token = _deadline.Token;
        using var endpoint = Bind();
        var port = ((IPEndPoint)endpoint.LocalEndPoint!).Port;
        await using var client = new XiaomiKcpLink(IPAddress.Loopback, IPAddress.Loopback, port);
        var hello = new byte[] { 1 };
        await client.SendAsync(hello, token, waitForAck: false);
        await using var server = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        CollectionAssert.AreEqual(hello, await server.ReceiveAsync(token));

        Task<byte[]> ReceiveAsync(CancellationToken request) =>
            clientReceives ? client.ReceiveAsync(request) : server.ReceiveAsync(request);

        // 在两次接收之间不等发包或 ACK，取消完成时同一条 KCP 通道就必须能再次读取。
        for (var i = 0; i < 8; i++)
        {
            using var cancel = new CancellationTokenSource();
            var pending = ReceiveAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending).WaitAsync(token);
        }

        var next = ReceiveAsync(token);
        var frame = new byte[] { 6, 1, 2, 101 };
        if (clientReceives) await server.SendAsync(frame, token);
        else await client.SendAsync(frame, token);
        CollectionAssert.AreEqual(frame, await next);
    }
}
