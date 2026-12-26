// UniversalClipboard 服务协商参考 HyperClix 37d8b46 (MIT)，在 PC 主连接上按需接收内容。
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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

    sealed partial class ServiceChannel : IXiaomiClipboardMedia
    {
        public XiaomiClipboardPackets? ClipboardPackets
        {
            get
            {
                if (logical.Service is not (XiaomiLyraProtocol.PhoneClipboardService or XiaomiLyraProtocol.PcClipboardService) ||
                    logical.Closed.IsCancellationRequested || logical.Auth is not { Complete: true } auth ||
                    auth.PeerFullId != owner.PeerFullId || owner._clipboard is not { Images: true }) return null;
                return media switch
                {
                    XiaomiMediaClient client => client.OpenClipboardPackets(logical.Closed),
                    XiaomiMediaServer server => server.OpenClipboardPackets(logical.Closed),
                    _ => null
                };
            }
        }
    }

    private void UpdateClipboardCapability(NetworkDevice device)
    {
        bool matches = (device.ShortId.Length == 0 || device.ShortId.Equals(_peerShort, StringComparison.OrdinalIgnoreCase))
            && (device.FullId.IsEmpty || Ascii.EqualsIgnoreCase(device.FullId.Span, PeerFullId));
        bool enabled = false;
        foreach (var service in device.Services)
        {
            if (service.App != "com.milink.service" || service.Name != "universalClipboard") continue;
            // 部分地区只上报服务名。存在明确的关闭标记时，重复的开启项不能恢复授权。
            enabled = (!service.HasStatus || service.Status == 1) &&
                (service.Data.IsEmpty || (service.Data[0] & 1) != 0);
            if (!enabled) break;
        }
        _clipboardAvailable = matches && enabled;
        _capabilityQuery?.TrySetResult();
        if (!_clipboardAvailable) _clipboard?.Disable();
    }

    internal Task SyncClipboardAsync(IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, Action ready, CancellationToken token) =>
        SyncClipboardAsync(default, outgoing.Select(text => new ClipboardContent(text)),
            () => (content, ct) => received(content.Text!, ct), ready, token);

    internal async Task SyncClipboardAsync(ClipboardOptions options, IAsyncEnumerable<ClipboardContent> outgoing,
        Func<ClipboardWrite> prepareWrite, Action ready, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _networking.Closed.IsCancellationRequested ||
            PeerFullId == _account.FullId)
            throw new TransferDeviceUnavailableException();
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
        var link = new ClipboardLink(this, stop) { Images = options.Images };
        if (Interlocked.CompareExchange(ref _clipboard, link, null) != null)
            throw new InvalidOperationException("这台设备已在同步剪贴板。");
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!_clipboardAvailable) throw new ClipboardUnavailableException();
            var manual = (outgoing as ClipboardOutbox)?.OpenManualQueue(stop.Token);
            ready();
            await XiaomiClipboard.RunAsync(link, options, outgoing, prepareWrite, stop.Token, manual);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ClipboardUnavailableException();
        }
        finally
        {
            await stop.CancelAsync();
            _clipboard = null;
            link.Topics.Writer.TryComplete();
            link.Requests.Writer.TryComplete();
        }
    }

    private sealed class ClipboardLink(XiaomiLyraClient client, CancellationTokenSource stop) : IXiaomiClipboardLink
    {
        internal bool Images { get; init; }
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

        public Task SendTopicAsync(byte[] frame, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (client._clipboard != this || !client._clipboardAvailable ||
                client._networking?.Auth?.Complete != true || client._networking.Closed.IsCancellationRequested)
                throw new ClipboardUnavailableException();
            return client.SendNetworkingAsync(1, frame, cancellationToken);
        }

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
