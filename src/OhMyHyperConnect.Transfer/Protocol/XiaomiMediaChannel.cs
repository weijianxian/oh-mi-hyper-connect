// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Net;
using System.Net.Sockets;

namespace OhMyHyperConnect.Transfer.Protocol;

internal interface IXiaomiMediaChannel : IAsyncDisposable
{
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    Task<byte[]> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed class XiaomiMediaClient : IXiaomiMediaChannel
{
    readonly XiaomiKcpLink _link;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    bool _associated;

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
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var application = XiaomiLyraMedia.ApplicationData(data.Span);
        var encrypted = XiaomiLyraMedia.Encrypt(_key, application);
        await _send.WaitAsync(cancellationToken);
        try { await _link.SendAsync(encrypted, cancellationToken); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                var association = XiaomiLyraMedia.Decode(packet);
                if (association.Kind is 0 or 4 && association.Id == _sdkId)
                    _associated = true;
                continue;
            }
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var decoded = XiaomiLyraMedia.Decode(clear);
            if (decoded.Kind is 0 or 4 && decoded.Id == _sdkId)
            {
                _associated = true;
                continue;
            }
            if (decoded.Kind == 1 &&
                decoded.Values.TryGetValue(0, out var data))
                return data;
        }
    }

    async Task WaitAssociationAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!_associated)
        {
            var packet = await _link.ReceiveAsync(timeout.Token);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                var decoded = XiaomiLyraMedia.Decode(packet);
                if (decoded.Kind is 0 or 4 && decoded.Id == _sdkId)
                    _associated = true;
                continue;
            }
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var media = XiaomiLyraMedia.Decode(clear);
            if (media.Kind is 0 or 4 && media.Id == _sdkId)
                _associated = true;
        }
    }

    public ValueTask DisposeAsync()
    {
        _send.Dispose();
        return _link.DisposeAsync();
    }
}

internal sealed class XiaomiMediaServer : IXiaomiMediaChannel
{
    const int MediaReadyDelayMilliseconds = 400;

    readonly Socket _socket;
    readonly IPAddress _peerIp;
    readonly uint _sdkId;
    readonly byte[] _key;
    readonly SemaphoreSlim _send = new(1, 1);
    XiaomiKcpServerLink? _link;

    XiaomiMediaServer(
        Socket socket, IPAddress peerIp, uint sdkId, byte[] key)
    {
        _socket = socket;
        _peerIp = peerIp;
        _sdkId = sdkId;
        _key = key;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    internal int Port { get; }

    internal static XiaomiMediaServer Bind(
        IPAddress localIp, IPAddress peerIp, uint sdkId, byte[] key)
    {
        var socket = new Socket(
            AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(localIp, 0));
        return new XiaomiMediaServer(socket, peerIp, sdkId, key);
    }

    internal async Task AcceptAssociationAsync(CancellationToken cancellationToken)
    {
        _link = await XiaomiKcpServerLink.StartAsync(
            _socket, _peerIp, cancellationToken);
        while (true)
        {
            var packet = await _link.ReceiveAsync(cancellationToken);
            XiaomiSdkPacket media;
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
            {
                media = XiaomiLyraMedia.Decode(packet);
            }
            else
            {
                var clear = XiaomiLyraMedia.Decrypt(_key, packet);
                media = XiaomiLyraMedia.Decode(clear);
            }
            if (media.Kind is 0 or 4 && media.Id == _sdkId)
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
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        var plain = XiaomiLyraMedia.ApplicationData(data.Span);
        var packet = XiaomiLyraMedia.Encrypt(_key, plain);
        await _send.WaitAsync(cancellationToken);
        try { await link.SendAsync(packet, cancellationToken); }
        finally { _send.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var link = _link
            ?? throw new InvalidOperationException("Xiaomi media is not associated");
        while (true)
        {
            var packet = await link.ReceiveAsync(cancellationToken);
            if (packet.AsSpan().StartsWith(XiaomiLyraMedia.Magic))
                continue;
            var clear = XiaomiLyraMedia.Decrypt(_key, packet);
            var media = XiaomiLyraMedia.Decode(clear);
            if (media.Kind == 1 && media.Values.TryGetValue(0, out var data))
                return data;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_link is not null) await _link.DisposeAsync();
        _socket.Dispose();
        _send.Dispose();
    }
}
