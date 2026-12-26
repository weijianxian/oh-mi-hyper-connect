// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace OhMyHyperConnect.Transfer.Protocol;

internal interface IXiaomiMediaChannel : IAsyncDisposable
{
    // CAST 输入只需按顺序加入可靠发送队列，其余操作仍等到对端确认。
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true);
    Task<byte[]> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed partial class XiaomiMediaClient : IXiaomiMediaChannel
{
    readonly XiaomiKcpLink _link;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    readonly XiaomiLyraMedia.Reader _reader = new();

    XiaomiMediaClient(XiaomiKcpLink link, uint sdkId, byte[] key)
    {
        _link = link;
        _sdkId = sdkId;
        _key = key;
    }

    internal static async Task<XiaomiMediaClient> ConnectAsync(
        IPAddress localIp, IPAddress peerIp, ushort port, uint sdkId,
        byte[] key, CancellationToken cancellationToken)
    {
        var link = new XiaomiKcpLink(localIp, peerIp, port);
        var client = new XiaomiMediaClient(link, sdkId, key);
        try
        {
            await link.SendAsync(
                XiaomiLyraMedia.Association(sdkId), cancellationToken);
            await client.WaitAssociationAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task SendAsync(
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true)
    {
        var application = XiaomiLyraMedia.ApplicationData(data.Span);
        var encrypted = XiaomiLyraMedia.Encrypt(_key, application);
        await _send.WaitAsync(cancellationToken);
        try { await _link.SendAsync(encrypted, cancellationToken, waitForAck); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            var decoded = _reader.Read(_key, packet);
            if (decoded?.Kind == 1 &&
                decoded.Values.TryGetValue(0, out var data))
                return data;
        }
    }

    async Task WaitAssociationAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            var packet = await _link.ReceiveAsync(timeout.Token);
            var media = _reader.Read(_key, packet);
            if (media is { Kind: 0 or 4 } && media.Id == _sdkId) return;
        }
    }

    public ValueTask DisposeAsync()
    {
        _send.Dispose();
        return _link.DisposeAsync();
    }
}

internal sealed partial class XiaomiMediaServer : IXiaomiMediaChannel
{
    internal long NotificationStartedAt { get; private set; }

    const int MediaReadyDelayMilliseconds = 400;

    readonly Socket _socket;
    readonly IPAddress _peerIp;
    readonly XiaomiLyraMedia.Reader _reader;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    XiaomiKcpServerLink? _link;

    XiaomiMediaServer(
        Socket socket, IPAddress peerIp, uint sdkId, byte[] key, bool notificationRpc)
    {
        _socket = socket;
        _peerIp = peerIp;
        _reader = new XiaomiLyraMedia.Reader(notificationRpc);
        _sdkId = sdkId;
        _key = key;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    internal int Port { get; }

    internal static XiaomiMediaServer Bind(
        IPAddress localIp, IPAddress peerIp, uint sdkId, byte[] key, bool notificationRpc = false)
    {
        var socket = new Socket(
            AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(localIp, 0));
            return new XiaomiMediaServer(socket, peerIp, sdkId, key, notificationRpc);
        }
        catch
        {
            socket.Dispose();
            if (notificationRpc) CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    internal async Task AcceptAssociationAsync(CancellationToken cancellationToken)
    {
        _link = await XiaomiKcpServerLink.StartAsync(
            _socket, _peerIp, cancellationToken);
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            if (_reader.NotificationRpc && !packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
                throw new InvalidDataException("通知通道尚未完成媒体关联。");
            var media = _reader.Read(_key, packet);
            if (media is { Kind: 0 or 4 } && media.Id == _sdkId)
            {
                await _link.SendAsync(
                    XiaomiLyraMedia.ServerInfo(_sdkId),
                    cancellationToken);
                // The phone can drop the first encrypted application frame if
                // MiExpress starts while the server_info ACK is still queued.
                // The setup delay is invisible once the transfer starts.
                await Task.Delay(
                    TimeSpan.FromMilliseconds(MediaReadyDelayMilliseconds),
                    cancellationToken);
                return;
            }
        }
    }

    public async Task SendAsync(
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        var plain = XiaomiLyraMedia.ApplicationData(data.Span);
        var packet = XiaomiLyraMedia.Encrypt(_key, plain);
        await _send.WaitAsync(cancellationToken);
        try { await link.SendAsync(packet, cancellationToken, waitForAck); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        using var fragments = _reader.NotificationRpc
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        var first = true;
        while (true)
        {
            var packet = await link.ReceiveAsync(fragments?.Token ?? cancellationToken);
            if (fragments != null && first) NotificationStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var media = _reader.Read(_key, packet);
            if (media?.Kind == 1 && media.Values.TryGetValue(0, out var data))
                return data;
            if (media == null && fragments != null && first)
            {
                // 即使后续分片一直没有到达，也要在重组时限内释放通知正文。
                fragments.CancelAfter(TimeSpan.FromSeconds(15));
                first = false;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_reader.NotificationRpc)
        {
            _reader.ClearPending();
            CryptographicOperations.ZeroMemory(_key);
        }
        if (_link is not null) await _link.DisposeAsync();
        _socket.Dispose();
        _send.Dispose();
    }
}
