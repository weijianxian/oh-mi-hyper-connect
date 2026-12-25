// UniversalClipboard 服务协商参考 HyperClix 37d8b46 (MIT)，在 PC 主连接上按需接收内容。
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private volatile ClipboardLink? _clipboard;
    private volatile bool _clipboardAvailable;
    private volatile TaskCompletionSource? _capabilityQuery;

    private void UpdateClipboardCapability(NetworkDevice device)
    {
        // 部分地区的系统只上报服务名。存在能力字节时，最低位才表示是否开启。
        _clipboardAvailable = device.Services.Any(service =>
            service.App == "com.milink.service" && service.Name == "universalClipboard" &&
            (service.Data.IsEmpty || (service.Data[0] & 1) != 0));
        _capabilityQuery?.TrySetResult();
        if (!_clipboardAvailable) _clipboard?.Disable();
    }

    internal async Task SyncClipboardAsync(IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, Action ready, CancellationToken token)
    {
        if (!_clipboardAvailable)
        {
            // 手机的开关可能在投屏或文件传输期间改变，再次启用时主动刷新服务列表。
            var query = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _capabilityQuery = query;
            try
            {
                await SendDeviceInfoAsync(token);
                await query.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            }
            catch (TimeoutException) { throw new ClipboardUnavailableException(); }
            finally { _capabilityQuery = null; }
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var link = new ClipboardLink(this, stop);
        if (Interlocked.CompareExchange(ref _clipboard, link, null) != null)
            throw new InvalidOperationException("这台设备已在同步剪贴板。");
        try
        {
            token.ThrowIfCancellationRequested();
            if (!_clipboardAvailable) throw new ClipboardUnavailableException();
            ready();
            await XiaomiClipboard.RunAsync(link, outgoing, received, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ClipboardUnavailableException();
        }
        finally
        {
            _clipboard = null;
            link.Topics.Writer.TryComplete();
            link.Requests.Writer.TryComplete();
        }
    }

    private sealed class ClipboardLink(XiaomiLyraClient client, CancellationTokenSource stop) : IXiaomiClipboardLink
    {
        internal Channel<LogicalDecoded> Requests { get; } = Channel.CreateBounded<LogicalDecoded>(4);
        internal Channel<IReadOnlyList<Advertisement>> Topics { get; } =
            Channel.CreateBounded<IReadOnlyList<Advertisement>>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

        internal void Disable()
        {
            // 立即取消正在拉取的全文和排队的写入。此时本机也可能已经关闭这条通道。
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public Task SendTopicAsync(byte[] frame, CancellationToken cancellationToken) =>
            client.SendNetworkingAsync(1, frame, cancellationToken);

        public Task<IReadOnlyList<Advertisement>> ReceiveTopicAsync(CancellationToken cancellationToken) =>
            Topics.Reader.ReadAsync(cancellationToken).AsTask();

        public Task<IXiaomiMediaChannel> OpenClipboardAsync(CancellationToken cancellationToken) =>
            client.OpenMediaAsync(XiaomiLyraProtocol.PhoneClipboardService,
                XiaomiLyraProtocol.PairTrust, [], cancellationToken);

        public async Task<IXiaomiMediaChannel> AcceptClipboardAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return await client.AcceptMediaAsync(Requests.Reader, cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                    error is IOException or InvalidDataException or CryptographicException or SocketException
                        or OperationCanceledException or RemoteCancelledException)
                {
                    // 对端撤回某一次内容请求后，继续等待下一次独立请求。
                }
            }
        }
    }
}
