// 文本请求与应答参考 HyperClix 37d8b46 (MIT) 的 features/clipboard/{fetch,serve}.rs。
// 并发数和空闲超时参考 mi-hyperconnect-lite b3bfcd0 (MIT) 的 features/clipboard。
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal interface IXiaomiClipboardLink
{
    // 主连接只将已完整解帧的剪贴板通告交给此订阅。
    Task SendTopicAsync(byte[] frame, CancellationToken cancellationToken);
    Task<IReadOnlyList<Advertisement>> ReceiveTopicAsync(CancellationToken cancellationToken);
    Task<IXiaomiMediaChannel> OpenClipboardAsync(CancellationToken cancellationToken);
    Task<IXiaomiMediaChannel> AcceptClipboardAsync(CancellationToken cancellationToken);
}

internal static class XiaomiClipboard
{
    private const ulong TextRequest = 0;
    private const ulong TextResponse = 2;
    // XiaomiLyraMedia 的外帧、加密开销和应用数据头。
    internal const int MaxMediaBytes = ushort.MaxValue - 8 - 28 - 26;

    internal static Task RunAsync(
        IXiaomiClipboardLink link, IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, CancellationToken cancellationToken) =>
        RunAsync(link, default, outgoing.Select(text => new ClipboardContent(text)),
            () => (content, token) => received(content.Text!, token), cancellationToken);

    internal static async Task RunAsync(IXiaomiClipboardLink link, ClipboardOptions formats,
        IAsyncEnumerable<ClipboardContent> outgoing, Func<ClipboardWrite> prepareWrite,
        CancellationToken cancellationToken, ChannelReader<ClipboardTextSend>? manual = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        using var cache = new XiaomiClipboardCache(TimeProvider.System);
        await using var changes = outgoing.GetAsyncEnumerator(token);
        var pending = new List<Task>();
        (Task<ClipboardContent?> Result, ClipboardWrite Write, CancellationTokenSource Deadline)? fetch = null;

        Task<T> Track<T>(Task<T> task)
        {
            pending.Add(task);
            return task;
        }

        async Task FinishFetchAsync(bool superseded)
        {
            if (fetch is not { } current) return;
            fetch = null;
            using var deadline = current.Deadline;
            if (superseded) await deadline.CancelAsync();
            var content = await current.Result;
            pending.Remove(current.Result);
            if (content != null && !deadline.IsCancellationRequested) await DeliverAsync(content, current.Write);
        }

        async Task DeliverAsync(ClipboardContent content, ClipboardWrite write)
        {
            token.ThrowIfCancellationRequested();
            if (!cache.IsManualEcho(content) && cache.ChangeContent(content)) await write(content, token);
        }

        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
            var server = Parallel.ForEachAsync(AcceptAsync(link), options,
                (channel, ct) => ServeAsync(channel, cache, formats, ct));
            pending.Add(server);
            var topic = Track(link.ReceiveTopicAsync(token));
            var local = Track(changes.MoveNextAsync().AsTask());
            var send = manual == null ? null : Track(manual.ReadAsync(token).AsTask());

            // 串行决定剪贴板更新顺序。等待全文期间继续读取两端的新变化。
            while (true)
            {
                var ready = await Task.WhenAny(pending);
                token.ThrowIfCancellationRequested();
                if (ready == server)
                {
                    await server;
                    return;
                }
                if (ready == local)
                {
                    pending.Remove(local);
                    if (!await local) continue;
                    var content = changes.Current.For(formats);
                    // 即使用户又复制了相同的内容，也不能让之前的远端请求覆盖本机剪贴板。
                    await FinishFetchAsync(superseded: true);
                    if (content == null || EncodeContent(content) is not { } item)
                    {
                        cache.ChangeText(null);
                    }
                    else if (cache.ChangeContent(content))
                    {
                        var sequence = cache.Publish(item);
                        await link.SendTopicAsync(EncodeTopic(sequence, item), token);
                    }
                    local = Track(changes.MoveNextAsync().AsTask());
                }
                else if (send != null && ready == send)
                {
                    pending.Remove(send);
                    // 手动项逐条通告，允许重复发送相同文本。它不代表本机复制，也不打断远端拉取。
                    await SendManualAsync(link, cache, await send, token);
                    send = Track(manual!.ReadAsync(token).AsTask());
                }
                else if (ready == topic)
                {
                    pending.Remove(topic);
                    foreach (var announcement in await topic)
                    {
                        var ad = formats.Html ? announcement : announcement with { HtmlIndex = -1, InlineHtml = null };
                        if (!cache.Remember(ad)) continue;
                        var image = formats.Images && ad.ImageIndex >= 0;
                        var write = image || ad.TextIndex >= 0 || ad.HtmlIndex >= 0 ? prepareWrite() : null;
                        await FinishFetchAsync(superseded: true);
                        if (write == null) continue;
                        var needsFetch = image || ad.TextIndex >= 0 && ad.InlineText == null ||
                            ad.HtmlIndex >= 0 && ad.InlineHtml == null;
                        if (!needsFetch && (ad.InlineText != null || ad.InlineHtml != null))
                        {
                            await DeliverAsync(new ClipboardContent(ad.InlineText, ad.InlineHtml), write);
                            continue;
                        }
                        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(30));
                        fetch = (Track(FetchAsync(link, ad, image, deadline.Token)), write, deadline);
                    }
                    topic = Track(link.ReceiveTopicAsync(token));
                }
                else
                {
                    await FinishFetchAsync(superseded: false);
                }
            }
        }
        finally
        {
            await stop.CancelAsync();
            // 先等待读取、媒体通道和 MoveNextAsync 退出，再释放枚举器。
            await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            fetch?.Deadline.Dispose();
        }
    }

    private static async Task SendManualAsync(IXiaomiClipboardLink link, XiaomiClipboardCache cache,
        ClipboardTextSend send, CancellationToken token)
    {
        if (send.TakeText() is not { } text) return;
        if (EncodeText(text) is not { } encoded)
        {
            send.Complete(ClipboardTextResult.InvalidText);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, send.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var item = new Publication(encoded, null, default, send);
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            var sequence = cache.Publish(item);
            await link.SendTopicAsync(EncodeTopic(sequence, item), timeout.Token);
            send.Announced(encoded.Length <= PreviewBytes);
        }
        catch (Exception error) when (!token.IsCancellationRequested && IsChannelFailure(error))
        {
            var result = send.CancellationToken.IsCancellationRequested ? ClipboardTextResult.Cancelled :
                timeout.IsCancellationRequested || error is TimeoutException ? ClipboardTextResult.TimedOut :
                ClipboardTextResult.AnnounceFailed;
            cache.Withdraw(item, result);
        }
    }

    private static async Task<ClipboardContent?> FetchAsync(
        IXiaomiClipboardLink link, Advertisement ad, bool image, CancellationToken cancellationToken)
    {
        if (image)
        {
            try
            {
                await using var channel = await link.OpenClipboardAsync(cancellationToken);
                var picture = await XiaomiClipboardImages.FetchAsync(channel, ad, cancellationToken);
                if (picture != null) return picture;
            }
            catch (Exception error) when (IsChannelFailure(error)) { }
            // 混合公告里图片不可用时，关闭 FILE 流，再从新通道读取原下标的文字。
            if (cancellationToken.IsCancellationRequested || ad.TextIndex < 0 && ad.HtmlIndex < 0) return null;
        }

        var text = ad.TextIndex < 0 ? null : ad.InlineText;
        var html = ad.HtmlIndex < 0 ? null : ad.InlineHtml;
        var fetchText = ad.TextIndex >= 0 && text == null;
        var fetchHtml = ad.HtmlIndex >= 0 && html == null;
        if (!fetchText && !fetchHtml)
            return text == null && html == null ? null : new ClipboardContent(text, html);

        ClipboardContent? inline = text == null && html == null ? null : new ClipboardContent(text, html);
        try
        {
            await using var channel = await link.OpenClipboardAsync(cancellationToken);
            if (fetchText)
                text = await FetchTextAsync(channel, ad.Sequence, ad.TextIndex, TextMime, cancellationToken);
            if (fetchHtml)
            {
                // 部分手机只提供组合项的纯文本。附加格式失败时仍可交付已校验的文本。
                using var optional = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (text != null) optional.CancelAfter(TimeSpan.FromSeconds(3));
                try { html = await FetchTextAsync(channel, ad.Sequence, ad.HtmlIndex, HtmlMime, optional.Token); }
                catch (Exception error) when (text != null && IsChannelFailure(error)) { }
            }
            return text == null && html == null ? null : new ClipboardContent(text, html);
        }
        catch (Exception error) when (IsChannelFailure(error)) { return inline; }
    }

    private static async Task<string?> FetchTextAsync(IXiaomiMediaChannel channel, byte sequence, int index,
        byte code, CancellationToken token)
    {
        var request = new ClipboardTextRequest { Sequence = sequence, Item = (ulong)index, Code = code };
        var message = new ClipboardEnvelope { Kind = TextRequest, TextRequest = request };
        await channel.SendAsync(message.ToByteArray(), token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var data = await channel.ReceiveAsync(token);
            if (data.Length is 0 or > MaxMediaBytes) return null;
            var reply = ClipboardEnvelope.Parser.ParseFrom(data);
            if (reply.Kind != TextResponse) continue;
            var body = reply.TextResponse;
            if (body == null || body.Status != 0 || body.Sequence != sequence ||
                body.Item != request.Item) return null;
            return DecodeText(body.Text.Span);
        }
    }

    private static async IAsyncEnumerable<IXiaomiMediaChannel> AcceptAsync(
        IXiaomiClipboardLink link, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
            yield return await link.AcceptClipboardAsync(cancellationToken);
    }

    private static async ValueTask ServeAsync(
        IXiaomiMediaChannel channel, XiaomiClipboardCache cache, ClipboardOptions formats,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var media = channel;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (!idle.IsCancellationRequested)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var data = await media.ReceiveAsync(idle.Token);
                if (data.Length is 0 or > MaxMediaBytes) return;
                var envelope = ClipboardEnvelope.Parser.ParseFrom(data);
                if (formats.Images && envelope.Kind is XiaomiClipboardImages.InfoRequest or XiaomiClipboardImages.ContentRequest)
                {
                    await XiaomiClipboardImages.ServeAsync(channel, cache, data, idle.Token);
                    continue;
                }
                if (envelope.Kind != TextRequest || envelope.TextRequest is not { } request) continue;
                var response = new ClipboardTextResponse
                {
                    Sequence = request.Sequence, Item = request.Item, Code = request.Code,
                };
                // proto3 可省略值为 0 的 sequence 和 item。缺省序号只匹配当前订阅缓存中序号为 0 的通告。
                var entry = request.HasCode && request.Item == 0
                    ? cache.FindEntry(request.Sequence, serveText: request.Code == TextMime) : null;
                var text = request.Code switch
                {
                    TextMime => entry?.Item.Text,
                    HtmlMime when formats.Html => entry?.Item.Html,
                    _ => null
                };
                if (text is null) response.Status = 1;
                else response.Text = text;
                var reply = new ClipboardEnvelope { Kind = TextResponse, TextResponse = response };
                if (text != null && entry?.Item.Manual is { } send)
                {
                    using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(idle.Token, send.CancellationToken);
                    try
                    {
                        await media.SendAsync(reply.ToByteArray(), requestStop.Token);
                        cache.FinishReply(entry, sent: true);
                    }
                    catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsChannelFailure(error))
                    {
                        cache.FinishReply(entry, sent: false);
                        return;
                    }
                }
                else await media.SendAsync(reply.ToByteArray(), idle.Token);
            }
        }
        catch (Exception error) when (IsChannelFailure(error))
        {
            // 单条内容通道断开或超时后，主连接仍可接收下一次请求。
        }
    }

    private static bool IsChannelFailure(Exception error) =>
        error is OperationCanceledException or TimeoutException or IOException or InvalidDataException or
            SocketException or ChannelClosedException or ObjectDisposedException or CryptographicException or
            RemoteCancelledException;
}
