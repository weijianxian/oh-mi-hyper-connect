// 文本请求与应答参考 HyperClix 37d8b46 (MIT) 的 features/clipboard/{fetch,serve}.rs。
// 并发数和空闲超时参考 mi-hyperconnect-lite b3bfcd0 (MIT) 的 features/clipboard。
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal interface IXiaomiClipboardLink
{
    // 完整的 MessageCenterNetworkingFrame，模块号 1 由主连接处理。
    Task SendTopicAsync(byte[] frame, CancellationToken cancellationToken);
    Task<byte[]> ReceiveTopicAsync(CancellationToken cancellationToken);
    Task<IXiaomiMediaChannel> OpenClipboardAsync(CancellationToken cancellationToken);
    Task<IXiaomiMediaChannel> AcceptClipboardAsync(CancellationToken cancellationToken);
}

internal static class XiaomiClipboard
{
    private const ulong TextRequest = 0;
    private const ulong TextResponse = 2;
    // XiaomiLyraMedia 的外帧、加密开销和应用数据头。
    private const int MaxMediaBytes = ushort.MaxValue - 8 - 28 - 26;

    internal static async Task RunAsync(
        IXiaomiClipboardLink link, IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        using var cache = new XiaomiClipboardCache(TimeProvider.System);
        await using var changes = outgoing.GetAsyncEnumerator(token);
        var pending = new List<Task>();
        (Task<string?> Result, CancellationTokenSource Deadline)? fetch = null;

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
            var text = await current.Result;
            pending.Remove(current.Result);
            if (text is not null && !deadline.IsCancellationRequested) await DeliverAsync(text);
        }

        async Task DeliverAsync(string text)
        {
            token.ThrowIfCancellationRequested();
            if (cache.ChangeText(text)) await received(text, token);
        }

        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
            var server = Parallel.ForEachAsync(AcceptAsync(link), options,
                (channel, ct) => ServeAsync(channel, cache, ct));
            pending.Add(server);
            var topic = Track(link.ReceiveTopicAsync(token));
            var local = Track(changes.MoveNextAsync().AsTask());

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
                    var text = changes.Current;
                    // 即使用户又复制了相同的内容，也不能让之前的远端请求覆盖本机剪贴板。
                    await FinishFetchAsync(superseded: true);
                    var bytes = EncodeText(text);
                    if (bytes is null)
                    {
                        cache.ChangeText(null);
                    }
                    else if (cache.ChangeText(text))
                    {
                        var sequence = cache.Publish(bytes);
                        await link.SendTopicAsync(EncodeTopic(sequence, bytes), token);
                    }
                    local = Track(changes.MoveNextAsync().AsTask());
                }
                else if (ready == topic)
                {
                    pending.Remove(topic);
                    foreach (var ad in DecodeTopics(await topic))
                    {
                        if (!cache.Remember(ad)) continue;
                        await FinishFetchAsync(superseded: true);
                        if (ad.TextIndex < 0) continue;
                        if (ad.InlineText is not null)
                        {
                            await DeliverAsync(ad.InlineText);
                            continue;
                        }
                        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(30));
                        fetch = (Track(FetchAsync(link, ad, deadline.Token)), deadline);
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

    private static async Task<string?> FetchAsync(
        IXiaomiClipboardLink link, Advertisement ad, CancellationToken cancellationToken)
    {
        try
        {
            await using var channel = await link.OpenClipboardAsync(cancellationToken);
            var request = new ClipboardTextRequest
            {
                Sequence = ad.Sequence, Item = (ulong)ad.TextIndex, Code = TextMime,
            };
            var message = new ClipboardEnvelope { Kind = TextRequest, TextRequest = request };
            await channel.SendAsync(message.ToByteArray(), cancellationToken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = await channel.ReceiveAsync(cancellationToken);
                if (data.Length is 0 or > MaxMediaBytes) return null;
                var reply = ClipboardEnvelope.Parser.ParseFrom(data);
                if (reply.Kind != TextResponse) continue;
                var body = reply.TextResponse;
                if (body is null || body.Status != 0 || body.Sequence != request.Sequence ||
                    body.Item != request.Item || body.Code != TextMime) return null;
                return DecodeText(body.Text.Span);
            }
        }
        catch (Exception error) when (IsChannelFailure(error)) { return null; }
    }

    private static async IAsyncEnumerable<IXiaomiMediaChannel> AcceptAsync(
        IXiaomiClipboardLink link, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
            yield return await link.AcceptClipboardAsync(cancellationToken);
    }

    private static async ValueTask ServeAsync(
        IXiaomiMediaChannel channel, XiaomiClipboardCache cache, CancellationToken cancellationToken)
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
                if (envelope.Kind != TextRequest || envelope.TextRequest is not { } request) continue;
                var response = new ClipboardTextResponse
                {
                    Sequence = request.Sequence, Item = request.Item, Code = request.Code,
                };
                var text = request.HasSequence && request.Item == 0 && request.Code == TextMime
                    ? cache.Find(request.Sequence) : null;
                if (text is null) response.Status = 1;
                else response.Text = text;
                var reply = new ClipboardEnvelope { Kind = TextResponse, TextResponse = response };
                await media.SendAsync(reply.ToByteArray(), idle.Token);
            }
        }
        catch (Exception error) when (IsChannelFailure(error))
        {
            // 单条内容通道断开或超时后，主连接仍可接收下一次请求。
        }
    }

    private static bool IsChannelFailure(Exception error) =>
        error is OperationCanceledException or TimeoutException or IOException or InvalidDataException or
            SocketException or ChannelClosedException or ObjectDisposedException or CryptographicException;
}
