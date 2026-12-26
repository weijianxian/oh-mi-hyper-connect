using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiClipboardTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task ShortTextSkipsDuplicatesAndEchoesInBothDirections()
    {
        await using var link = new Link();
        var topic = Convert.FromHexString("0804420E0A0C0002250AEC06E4B8ADE69687");
        // 纯 HTML 和普通 text/plain 文件都不能作为剪贴板纯文本。
        link.Incoming.Writer.TryWrite(Convert.FromHexString("080442090A0700022306ED0141"));
        link.Incoming.Writer.TryWrite(Convert.FromHexString("080442090A0700022408BD0142"));
        link.Incoming.Writer.TryWrite(topic);
        link.Incoming.Writer.TryWrite(topic);
        Assert.AreEqual("中文", await NextAsync(link.Received));
        link.Outgoing.Writer.TryWrite("中文");
        link.Outgoing.Writer.TryWrite("本地");
        link.Outgoing.Writer.TryWrite("本地");
        var sent = await NextAsync(link.Sent);
        Assert.AreEqual("本地", DecodeTopics(sent).Single().InlineText);
        link.Incoming.Writer.TryWrite(sent);
        link.Incoming.Writer.TryWrite(Topic(7, "下一条"));
        Assert.AreEqual("下一条", await NextAsync(link.Received));
        link.Outgoing.Writer.TryWrite("结束");
        Assert.AreEqual("结束", DecodeTopics(await NextAsync(link.Sent)).Single().InlineText);
        Assert.IsFalse(link.Opened.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task MixedTextAndHtmlRequestsPlainTextAtItsOriginalIndex()
    {
        await using var link = new Link();
        // 文件和 text/universal-both-text-html，扩展区不能作为正文。
        link.Incoming.Writer.TryWrite(Convert.FromHexString("0804420C0A0A000239130BEF03616263"));
        var media = await NextAsync(link.Opened);
        CollectionAssert.AreEqual(Convert.FromHexString("080012070809100118EC01"), await NextAsync(media.Sent));
        media.Incoming.Writer.TryWrite(Convert.FromHexString("0802220F0809100118EC012A06E4B8ADE69687"));
        Assert.AreEqual("中文", await NextAsync(link.Received));
        Assert.IsTrue(media.Closed.Task.IsCompleted);
    }

    [TestMethod]
    public async Task SeparateTextAndHtmlItemsAreFetchedAtTheirOwnIndices()
    {
        await using var link = new Link(new ClipboardOptions(Html: true));
        // 文本项与 HTML 项分别位于下标 0 和 1。
        link.Incoming.Writer.TryWrite(Convert.FromHexString("080442090A0700023408ECED00"));
        var channel = await NextAsync(link.Opened);
        var textRequest = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(channel.Sent)).TextRequest;
        Assert.AreEqual(4UL, textRequest.Sequence);
        Assert.AreEqual(0UL, textRequest.Item);
        Assert.AreEqual((uint)TextMime, textRequest.Code);
        channel.Incoming.Writer.TryWrite(ResponseAt(4, 0, TextMime, "纯文本"));
        var htmlRequest = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(channel.Sent)).TextRequest;
        Assert.AreEqual(4UL, htmlRequest.Sequence);
        Assert.AreEqual(1UL, htmlRequest.Item);
        Assert.AreEqual((uint)HtmlMime, htmlRequest.Code);
        channel.Incoming.Writer.TryWrite(ResponseAt(4, 1, HtmlMime, "<b>富文本</b>"));
        var content = await NextAsync(link.ReceivedContent);
        Assert.AreEqual("纯文本", content.Text);
        Assert.AreEqual("<b>富文本</b>", content.Html);
        await channel.Closed.Task.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task CompleteMultiItemPreviewSkipsTheContentChannel()
    {
        await using var link = new Link(new ClipboardOptions(Html: true));
        link.Incoming.Writer.TryWrite(MultiTopic(6, [TextMime, HtmlMime],
            (0, "内联文本"), (1, "<b>内联 HTML</b>")));
        var content = await NextAsync(link.ReceivedContent);
        Assert.AreEqual("内联文本", content.Text);
        Assert.AreEqual("<b>内联 HTML</b>", content.Html);
        Assert.IsFalse(link.Opened.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task PartialMultiItemPreviewStillFetchesTheMissingFormat()
    {
        await using var link = new Link(new ClipboardOptions(Html: true));
        link.Incoming.Writer.TryWrite(MultiTopic(6, [TextMime, HtmlMime], (0, "内联文本")));
        var channel = await NextAsync(link.Opened);
        var request = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(channel.Sent)).TextRequest;
        Assert.AreEqual(6UL, request.Sequence);
        Assert.AreEqual(1UL, request.Item);
        Assert.AreEqual((uint)HtmlMime, request.Code);
        channel.Incoming.Writer.TryWrite(ResponseAt(6, 1, HtmlMime, "<b>完整 HTML</b>"));
        var content = await NextAsync(link.ReceivedContent);
        Assert.AreEqual("内联文本", content.Text);
        Assert.AreEqual("<b>完整 HTML</b>", content.Html);
        await channel.Closed.Task.WaitAsync(Limit);
    }

    [TestMethod]
    public async Task FullPreviewIsFetchedAndNeverUsedAsFallback()
    {
        await using var link = new Link();
        var preview = new string('x', 2048);
        var full = preview + "手机上的剩余文字";
        link.Incoming.Writer.TryWrite(Topic(5, preview));
        var channel = await NextAsync(link.Opened);
        CollectionAssert.AreEqual(Convert.FromHexString("080012070805100018EC01"), await NextAsync(channel.Sent));
        channel.Incoming.Writer.TryWrite(Response(5, full));
        Assert.AreEqual(full, await NextAsync(link.Received));

        link.Incoming.Writer.TryWrite(Topic(6, preview));
        var oversized = await NextAsync(link.Opened);
        await NextAsync(oversized.Sent);
        oversized.Incoming.Writer.TryWrite(Response(6, new string('文', 20 * 1024 + 1)));
        await oversized.Closed.Task.WaitAsync(Limit);
        link.Incoming.Writer.TryWrite(Topic(7, "成功"));
        Assert.AreEqual("成功", await NextAsync(link.Received));
    }

    [TestMethod]
    public async Task TextResponseNeedNotEchoTheRequestedMime()
    {
        await using var link = new Link();
        link.Incoming.Writer.TryWrite(Topic(5, new string('x', 2048)));
        var channel = await NextAsync(link.Opened);
        var request = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(channel.Sent)).TextRequest;
        Assert.AreEqual((uint)TextMime, request.Code);
        channel.Incoming.Writer.TryWrite(new ClipboardEnvelope
        {
            Kind = 2,
            TextResponse = new ClipboardTextResponse
            {
                Sequence = 5, Item = 0, Text = ByteString.CopyFromUtf8("完整正文")
            }
        }.ToByteArray());
        Assert.AreEqual("完整正文", await NextAsync(link.Received));
        await channel.Closed.Task.WaitAsync(Limit);
    }

    [TestMethod]
    [DataRow("0802220F0806100018EC012A06E4B8ADE69687")] // 序号错误
    [DataRow("0802220F0805100118EC012A06E4B8ADE69687")] // 项索引错误
    [DataRow("080222110805100018EC0120012A06E4B8ADE69687")] // 已过期
    [DataRow("0802220B0805100018EC012A02E4B8")] // UTF-8 不完整
    [DataRow("0802220F0805100018EC012A06E4B8AD")] // Protobuf 截断
    public async Task InvalidResponseIsIsolatedToTheContentChannel(string hex)
    {
        await using var link = new Link();
        // advanced 置位时，即使带有很短的预览，也必须读取全文。
        link.Incoming.Writer.TryWrite(Convert.FromHexString("080442090A070002250BEC0141"));
        var channel = await NextAsync(link.Opened);
        await NextAsync(channel.Sent);
        channel.Incoming.Writer.TryWrite(Convert.FromHexString(hex));
        await channel.Closed.Task.WaitAsync(Limit);
        link.Incoming.Writer.TryWrite(Topic(6, "后续消息"));
        Assert.AreEqual("后续消息", await NextAsync(link.Received));
    }

    [TestMethod]
    public async Task ConcurrentChannelsServeOnlyMatchingPublishedTextWithinMediaLimit()
    {
        await using var link = new Link();
        var text = new string('汉', 20 * 1024);
        link.Outgoing.Writer.TryWrite(text + "x");
        link.Outgoing.Writer.TryWrite(text);
        link.Outgoing.Writer.Complete();
        var ad = DecodeTopics(await NextAsync(link.Sent)).Single();
        Assert.IsNull(ad.InlineText);
        var idle = link.Accept();
        var channel = link.Accept();
        var request = new ClipboardTextRequest { Sequence = ad.Sequence, Item = 0, Code = 236 };
        var envelope = new ClipboardEnvelope { Kind = 0, TextRequest = request };
        channel.Incoming.Writer.TryWrite(envelope.ToByteArray());
        var data = await NextAsync(channel.Sent);
        var reply = ClipboardEnvelope.Parser.ParseFrom(data);
        Assert.AreEqual(2UL, reply.Kind);
        Assert.AreEqual(0UL, reply.TextResponse.Status);
        Assert.AreEqual(236U, reply.TextResponse.Code);
        Assert.AreEqual(text, reply.TextResponse.Text.ToStringUtf8());
        var packet = XiaomiLyraMedia.Encrypt(new byte[32], XiaomiLyraMedia.ApplicationData(data));
        Assert.IsTrue(packet.Length <= ushort.MaxValue);
        Assert.IsFalse(idle.Closed.Task.IsCompleted);

        foreach (var invalid in new[]
        {
            new ClipboardTextRequest { Sequence = ad.Sequence + 256u, Item = 0, Code = 236 },
            new ClipboardTextRequest { Sequence = ad.Sequence, Item = 1, Code = 236 },
            new ClipboardTextRequest { Sequence = ad.Sequence, Item = 0, Code = 237 },
        })
        {
            envelope.TextRequest = invalid;
            channel.Incoming.Writer.TryWrite(envelope.ToByteArray());
            var failure = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(channel.Sent)).TextResponse;
            Assert.AreEqual(1UL, failure.Status);
            Assert.IsFalse(failure.HasText);
        }
    }

    [TestMethod]
    public async Task ImplicitZeroRequestMatchesOnlyTheCachedPublicationAtSequenceZero()
    {
        var copies = Channel.CreateUnbounded<ClipboardContent>();
        var outbox = new ClipboardOutbox(copies.Reader.ReadAllAsync(), CancellationToken.None);
        await using var link = new Link(new ClipboardOptions(Html: true), outbox);
        await PublishThroughSequence126Async(link, copies);
        copies.Writer.TryWrite(new ClipboardContent("正文", "<b>正文</b>"));
        Assert.AreEqual((byte)0, DecodeTopics(await NextAsync(link.Sent)).Single().Sequence);
        copies.Writer.TryWrite(new ClipboardContent("较新的文本"));
        Assert.AreEqual((byte)1, DecodeTopics(await NextAsync(link.Sent)).Single().Sequence);

        var channel = link.Accept();
        // proto3 省略 kind、sequence、item 的零值，与显式编码的请求等价。
        foreach (var hex in new[] { "120318EC01", "080012070800100018EC01" })
        {
            var response = await channel.RequestTextAsync(hex);
            Assert.AreEqual(0UL, response.Status);
            Assert.AreEqual(0U, response.Sequence);
            Assert.AreEqual(0UL, response.Item);
            Assert.AreEqual((uint)TextMime, response.Code);
            Assert.AreEqual("正文", response.Text.ToStringUtf8());
        }
        var html = await channel.RequestTextAsync("120318ED01");
        Assert.AreEqual(0UL, html.Status);
        Assert.AreEqual((uint)HtmlMime, html.Code);
        Assert.AreEqual("<b>正文</b>", html.Text.ToStringUtf8());

        foreach (var hex in new[]
        {
            "1200",             // 缺少 MIME
            "120318EF01",       // 组合公告码不能用作正文格式
            "1205100118EC01",   // item = 1
            "120608800218EC01", // sequence = 256，不能截断到 0
        })
        {
            await channel.AssertTextUnavailableAsync(hex);
        }

        // 三条缓存已全部换新，不能将省略序号的请求指向最近一次复制。
        copies.Writer.TryWrite(new ClipboardContent("第二条"));
        copies.Writer.TryWrite(new ClipboardContent("第三条"));
        await NextAsync(link.Sent);
        await NextAsync(link.Sent);
        await channel.AssertTextUnavailableAsync("120318EC01");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ImplicitZeroManualRequestRespectsTheOwningSessionAndCancellation(bool cancel)
    {
        var copies = Channel.CreateUnbounded<ClipboardContent>();
        var outbox = new ClipboardOutbox(copies.Reader.ReadAllAsync(), CancellationToken.None);
        await using var link = new Link(outbox: outbox);
        await PublishThroughSequence126Async(link, copies);
        using var stop = new CancellationTokenSource();
        var text = new string('字', 1000);
        var pending = outbox.SendAsync(text, null, stop.Token);
        Assert.AreEqual((byte)0, DecodeTopics(await NextAsync(link.Sent)).Single().Sequence);

        await using var other = new Link();
        await other.Accept().AssertTextUnavailableAsync("120318EC01");
        var channel = link.Accept();
        await channel.AssertTextUnavailableAsync("120318ED01");
        Assert.IsFalse(pending.IsCompleted);

        if (cancel)
        {
            stop.Cancel();
            await channel.AssertTextUnavailableAsync("120318EC01");
            Assert.AreEqual(ClipboardTextResult.Cancelled, await pending.WaitAsync(Limit));
            return;
        }

        var response = await channel.RequestTextAsync("120318EC01");
        Assert.AreEqual(0UL, response.Status);
        Assert.AreEqual(text, response.Text.ToStringUtf8());
        Assert.AreEqual(ClipboardTextResult.Supplied, await pending.WaitAsync(Limit));
    }

    private static async Task PublishThroughSequence126Async(Link link, Channel<ClipboardContent> copies)
    {
        // 初始序号随机，通过真实通告推进至回绕前一项。
        for (int i = 0; i < 127; i++)
        {
            copies.Writer.TryWrite(new ClipboardContent($"复制 {i}"));
            if (DecodeTopics(await NextAsync(link.Sent)).Single().Sequence == 126) return;
        }
        Assert.Fail("完整一轮通告未出现序号 126。");
    }

    [TestMethod]
    public async Task NewerRemoteOrLocalCopyCancelsPendingFetch()
    {
        await using var link = new Link();
        var first = Topic(1, new string('甲', 700));
        link.Incoming.Writer.TryWrite(first);
        var remote = await NextAsync(link.Opened);
        await NextAsync(remote.Sent);
        link.Incoming.Writer.TryWrite(first);
        link.Incoming.Writer.TryWrite(Topic(2, "更新"));
        Assert.AreEqual("更新", await NextAsync(link.Received));
        Assert.IsTrue(remote.Closed.Task.IsCompleted);
        Assert.IsFalse(link.Opened.Reader.TryPeek(out _));

        link.Incoming.Writer.TryWrite(Topic(3, new string('乙', 700)));
        var local = await NextAsync(link.Opened);
        await NextAsync(local.Sent);
        link.Outgoing.Writer.TryWrite("本机复制");
        Assert.AreEqual("本机复制", DecodeTopics(await NextAsync(link.Sent)).Single().InlineText);
        Assert.IsTrue(local.Closed.Task.IsCompleted);

        link.Incoming.Writer.TryWrite(Topic(4, new string('丙', 700)));
        var repeated = await NextAsync(link.Opened);
        await NextAsync(repeated.Sent);
        link.Outgoing.Writer.TryWrite("本机复制");
        await repeated.Closed.Task.WaitAsync(Limit);
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
        Assert.IsFalse(link.Received.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task CancellationWaitsForBothChannelDisposals()
    {
        await using var link = new Link();
        var serving = link.Accept();
        serving.Incoming.Writer.TryWrite(Convert.FromHexString("080012070805100018EC01"));
        CollectionAssert.AreEqual(Convert.FromHexString("080222090805100018EC012001"),
            await NextAsync(serving.Sent));
        link.Incoming.Writer.TryWrite(Topic(5, new string('字', 1000)));
        var fetching = await NextAsync(link.Opened);
        await NextAsync(fetching.Sent);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fetching.DisposeBarrier = release.Task;
        try
        {
            link.Stop();
            await Task.WhenAll(serving.Closed.Task, fetching.Closed.Task).WaitAsync(Limit);
            Assert.IsFalse(link.Session.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<OperationCanceledException>(() => link.Session.WaitAsync(Limit));
    }

    private static byte[] Topic(byte sequence, string text) => EncodeTopic(sequence, ByteString.CopyFromUtf8(text));

    private static byte[] MultiTopic(byte sequence, byte[] mimes, params (uint Index, string Text)[] values)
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
        int lengthSize = extended.Count < 127 ? 1 : 2;
        var raw = new byte[4 + mimes.Length + lengthSize + extended.Count];
        raw[0] = 0;
        raw[1] = 2;
        raw[2] = (byte)((((1 + mimes.Length) << 4) | (sequence & 15)));
        raw[3] = (byte)(sequence << 1);
        mimes.CopyTo(raw, 4);
        int offset = 4 + mimes.Length;
        offset += XiaomiMessageCenter.WriteLength(raw.AsSpan(offset), extended.Count);
        extended.CopyTo(raw, offset);
        return Wrap(raw);
    }

    private static byte[] Wrap(byte[] raw) => new MessageCenterNetworkingFrame
    {
        Kind = 4, Body = new MessageCenterBody { Raw = ByteString.CopyFrom(raw) },
    }.ToByteArray();

    private static byte[] Response(byte sequence, string text) => new ClipboardEnvelope
    {
        Kind = 2,
        TextResponse = new ClipboardTextResponse
        {
            Sequence = sequence, Item = 0, Code = 236, Text = ByteString.CopyFromUtf8(text),
        },
    }.ToByteArray();

    private static byte[] ResponseAt(byte sequence, ulong item, byte code, string text) =>
        new ClipboardEnvelope
        {
            Kind = 2,
            TextResponse = new ClipboardTextResponse
            {
                Sequence = sequence, Item = item, Code = code, Text = ByteString.CopyFromUtf8(text),
            },
        }.ToByteArray();

    private static Task<T> NextAsync<T>(Channel<T> channel) =>
        channel.Reader.ReadAsync().AsTask().WaitAsync(Limit);

    private sealed class Link : IXiaomiClipboardLink, IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<IXiaomiMediaChannel> _accepted = Channel.CreateUnbounded<IXiaomiMediaChannel>();
        internal readonly Channel<byte[]> Incoming = Channel.CreateUnbounded<byte[]>();
        internal readonly Channel<byte[]> Sent = Channel.CreateUnbounded<byte[]>();
        internal readonly Channel<string> Outgoing = Channel.CreateUnbounded<string>();
        internal readonly Channel<string> Received = Channel.CreateUnbounded<string>();
        internal readonly Channel<ClipboardContent> ReceivedContent = Channel.CreateUnbounded<ClipboardContent>();
        internal readonly Channel<Media> Opened = Channel.CreateUnbounded<Media>();
        internal Task Session { get; }

        internal Link(ClipboardOptions formats = default, ClipboardOutbox? outbox = null)
        {
            Session = XiaomiClipboard.RunAsync(this, formats,
                outbox ?? Outgoing.Reader.ReadAllAsync().Select(text => new ClipboardContent(text)),
                () => WriteContentAsync, _stop.Token, outbox?.OpenManualQueue(_stop.Token));
        }

        private async Task WriteContentAsync(ClipboardContent content, CancellationToken token)
        {
            if (content.Text != null) await Received.Writer.WriteAsync(content.Text, token);
            await ReceivedContent.Writer.WriteAsync(content, token);
        }

        public Task SendTopicAsync(byte[] frame, CancellationToken cancellationToken) =>
            Sent.Writer.WriteAsync(frame, cancellationToken).AsTask();

        public async Task<IReadOnlyList<Advertisement>> ReceiveTopicAsync(CancellationToken cancellationToken) =>
            DecodeTopics(await Incoming.Reader.ReadAsync(cancellationToken));

        public Task<IXiaomiMediaChannel> OpenClipboardAsync(CancellationToken cancellationToken)
        {
            var media = new Media();
            Opened.Writer.TryWrite(media);
            return Task.FromResult<IXiaomiMediaChannel>(media);
        }

        public Task<IXiaomiMediaChannel> AcceptClipboardAsync(CancellationToken cancellationToken) =>
            _accepted.Reader.ReadAsync(cancellationToken).AsTask();

        internal Media Accept()
        {
            var media = new Media();
            _accepted.Writer.TryWrite(media);
            return media;
        }

        internal void Stop() => _stop.Cancel();

        public async ValueTask DisposeAsync()
        {
            Stop();
            try { await Session.WaitAsync(Limit); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { _stop.Dispose(); }
        }
    }

    private sealed class Media : IXiaomiMediaChannel
    {
        internal readonly Channel<byte[]> Incoming = Channel.CreateUnbounded<byte[]>();
        internal readonly Channel<byte[]> Sent = Channel.CreateUnbounded<byte[]>();
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task DisposeBarrier { get; set; } = Task.CompletedTask;

        internal async Task<ClipboardTextResponse> RequestTextAsync(string hex)
        {
            Incoming.Writer.TryWrite(Convert.FromHexString(hex));
            var reply = ClipboardEnvelope.Parser.ParseFrom(await NextAsync(Sent));
            Assert.AreEqual(2UL, reply.Kind);
            Assert.IsNotNull(reply.TextResponse);
            return reply.TextResponse;
        }

        internal async Task AssertTextUnavailableAsync(string hex)
        {
            var response = await RequestTextAsync(hex);
            Assert.AreEqual(1UL, response.Status, hex);
            Assert.IsFalse(response.HasText, hex);
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true) =>
            Sent.Writer.WriteAsync(data.ToArray(), cancellationToken).AsTask();

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken) =>
            Incoming.Reader.ReadAsync(cancellationToken).AsTask();

        public ValueTask DisposeAsync()
        {
            Closed.TrySetResult();
            return new ValueTask(DisposeBarrier);
        }
    }
}
