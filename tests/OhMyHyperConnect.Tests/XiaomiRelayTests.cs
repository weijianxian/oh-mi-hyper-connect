using Google.Protobuf;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiRelayTests
{
    [TestMethod]
    public async Task MalformedFrameIsIgnoredAndLaterPageStillCompletes()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);

        query.Receive(XiaomiRelayQuery.Foreground, [0x80], channel);
        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            DisplayName = ByteString.CopyFromUtf8("浏览器"),
            Description = ByteString.CopyFromUtf8("网页"),
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            Kind = 1
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, [0xff], channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/page"),
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            SessionId = 7
        }.ToByteArray(), channel);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var preview = await query.WaitAsync(timeout.Token);
        Assert.IsNotNull(preview);
        Assert.AreEqual("com.example.browser", preview.PackageName);
        Assert.AreEqual("浏览器", preview.Name);
        Assert.AreEqual("https://example.org/page", preview.WebAddress?.AbsoluteUri);
        Assert.HasCount(1, channel.Sent);
        CollectionAssert.AreEqual(XiaomiCastProtocol.RelayReceived(7), channel.Sent[0]);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("about:blank")]
    [DataRow("https://name@example.org/")]
    public async Task InvalidBrowserAddressKeepsForegroundAndOnlyAcknowledgesTheLaterPage(string address)
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var pending = query.WaitAsync(timeout.Token);
        var package = ByteString.CopyFromUtf8("com.example.browser");

        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            PackageName = package,
            DisplayName = ByteString.CopyFromUtf8("浏览器"),
            Description = ByteString.CopyFromUtf8("当前标签页"),
            Kind = 1
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8(address),
            PackageName = package,
            SessionId = 7
        }.ToByteArray(), channel);
        Assert.IsFalse(query.Finished);

        // 有效页省略来源，仍须通过先前的浏览器通告匹配。
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/page"),
            SessionId = 9
        }.ToByteArray(), channel);
        var preview = await pending;
        Assert.IsNotNull(preview);
        Assert.AreEqual("com.example.browser", preview.PackageName);
        Assert.AreEqual("浏览器", preview.Name);
        Assert.AreEqual("当前标签页", preview.Description);
        Assert.AreEqual("https://example.org/page", preview.WebAddress?.AbsoluteUri);
        Assert.HasCount(1, channel.Sent);
        CollectionAssert.AreEqual(Convert.FromHexString("12060000000809100F2001"), channel.Sent[0]);
    }

    [TestMethod]
    public async Task RejectedBrowserPageIsOnlyReportedOnTimeoutAndCannotSupplyTheSource()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = query.WaitAsync(timeout.Token);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://name@example.org/"),
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            SessionId = 7
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/"),
            SessionId = 8
        }.ToByteArray(), channel);
        Assert.IsFalse(query.Finished);
        var preview = await pending;
        Assert.IsNotNull(preview);
        Assert.IsTrue(preview.AddressRejected);
        Assert.IsNull(preview.WebAddress);
        Assert.IsEmpty(channel.Sent);
    }

    [TestMethod]
    public async Task EmptyBrowserPageKeepsIntentSourceAndSessionChecks()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);
        var package = ByteString.CopyFromUtf8("test.app");
        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            PackageName = package,
            Kind = 1
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage { SessionId = 7 }.ToByteArray(), channel);

        var intent = new RelayAppIntent { Address = ByteString.CopyFromUtf8("https://example.org"), SessionId = 1 };
        query.Receive(XiaomiRelayQuery.AppIntent, intent.ToByteArray(), channel);
        intent.PackageName = ByteString.CopyFromUtf8("test.other");
        query.Receive(XiaomiRelayQuery.AppIntent, intent.ToByteArray(), channel);
        intent.PackageName = package;
        intent.SessionId = 0;
        query.Receive(XiaomiRelayQuery.AppIntent, intent.ToByteArray(), channel);
        Assert.IsFalse(query.Finished);

        intent.SessionId = 1;
        query.Receive(XiaomiRelayQuery.AppIntent, intent.ToByteArray(), channel);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var preview = await query.WaitAsync(timeout.Token);
        Assert.IsNotNull(preview);
        Assert.AreEqual("test.app", preview.PackageName);
        Assert.AreEqual("https://example.org/", preview.WebAddress?.AbsoluteUri);
        Assert.HasCount(1, channel.Sent);
        CollectionAssert.AreEqual(XiaomiCastProtocol.RelayReceived(1), channel.Sent[0]);
    }

    [TestMethod]
    public async Task LegacyVarintTrackTimeAndEmptyApplicationUpdateDoNotBreakQuery()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);
        var application = new RelayForeground
        {
            DisplayName = ByteString.CopyFromUtf8("浏览器"),
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            Kind = 1
        };
        query.Receive(XiaomiRelayQuery.Foreground,
            [.. application.ToByteArray(), 0x40, 0x01], channel);
        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground().ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/page"),
            SessionId = 9
        }.ToByteArray(), channel);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var preview = await query.WaitAsync(timeout.Token);
        Assert.IsNotNull(preview);
        Assert.AreEqual("com.example.browser", preview.PackageName);
        Assert.AreEqual("浏览器", preview.Name);
    }

    [TestMethod]
    public async Task ClearedForegroundStillAcceptsPageWithExplicitSource()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);

        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            PackageName = ByteString.CopyFromUtf8("com.miui.home")
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/page"),
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            SessionId = 11
        }.ToByteArray(), channel);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var preview = await query.WaitAsync(timeout.Token);
        Assert.IsNotNull(preview);
        Assert.AreEqual("com.example.browser", preview.PackageName);
        Assert.AreEqual("https://example.org/page", preview.WebAddress?.AbsoluteUri);
        Assert.HasCount(1, channel.Sent);
        CollectionAssert.AreEqual(XiaomiCastProtocol.RelayReceived(11), channel.Sent[0]);
    }

    [TestMethod]
    public async Task ClearedBrowserCannotSupplySourceForPackageLessPage()
    {
        using var source = new XiaomiLogical(1, 2, XiaomiLyraProtocol.CastService, 16, []);
        var channel = new RecordingChannel();
        var query = new XiaomiRelayQuery(source);

        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            PackageName = ByteString.CopyFromUtf8("com.example.browser"),
            Kind = 1
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Foreground, new RelayForeground
        {
            PackageName = ByteString.CopyFromUtf8("com.miui.home")
        }.ToByteArray(), channel);
        query.Receive(XiaomiRelayQuery.Browser, new RelayWebPage
        {
            Address = ByteString.CopyFromUtf8("https://example.org/page"),
            SessionId = 12
        }.ToByteArray(), channel);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<OperationCanceledException>(() => query.WaitAsync(timeout.Token));
    }

    private sealed class RecordingChannel : IXiaomiMediaChannel
    {
        internal List<byte[]> Sent { get; } = [];

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken,
            bool waitForAck = true)
        {
            Sent.Add(data.ToArray());
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
