// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Net;
using System.Net.Sockets;
using KcpSharp;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiKcpLink : IAsyncDisposable
{
    readonly Socket _socket;
    readonly IKcpTransport<KcpConversation> _transport;
    readonly KcpConversation _conversation;
    readonly SemaphoreSlim _send = new(1, 1);

    internal XiaomiKcpLink(IPAddress localIp, IPAddress peerIp, int port)
    {
        XiaomiLyraDiscovery.VerifyRoute(localIp, peerIp);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.Bind(new IPEndPoint(localIp, 0));
            LocalPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;
            _socket.Connect(new IPEndPoint(peerIp, port));
            var options = new KcpConversationOptions
            {
                SendWindow = 4096,
                ReceiveWindow = 4096,
                RemoteReceiveWindow = 4096,
                UpdateInterval = 10,
                NoDelay = true,
                FastResend = 2,
                DisableCongestionControl = true,
                SendQueueSize = 4096,
                ReceiveQueueSize = 4096,
            };
            _transport = KcpSocketTransport.CreateConversation(
                _socket, new IPEndPoint(peerIp, port), unchecked((int)0x12345678), options);
            _transport.Start();
            _conversation = _transport.Connection;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    internal int LocalPort { get; }

    internal async Task SendAsync(
        ReadOnlyMemory<byte> packet, CancellationToken cancellationToken, bool waitForAck = true)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (!await _conversation.SendAsync(packet, cancellationToken))
                throw new IOException("KCP transport is closed");
            if (waitForAck && !await _conversation.FlushAsync(cancellationToken))
                throw new IOException("KCP transport is closed");
        }
        finally { _send.Release(); }
    }

    internal async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var result = await _conversation.WaitToReceiveAsync(cancellationToken)
            .AsTask().WaitAsync(cancellationToken);
        if (result.TransportClosed)
            throw new IOException("KCP transport is closed");
        var packet = new byte[result.BytesReceived];
        var received = await _conversation.ReceiveAsync(packet, cancellationToken)
            .AsTask().WaitAsync(cancellationToken);
        if (received.TransportClosed)
            throw new IOException("KCP transport is closed");
        if (received.BytesReceived == 0) throw new InvalidDataException("Empty KCP frame");
        return received.BytesReceived == packet.Length ? packet : packet[..received.BytesReceived];
    }

    public ValueTask DisposeAsync()
    {
        _conversation.Dispose();
        _transport.Dispose();
        _socket.Dispose();
        _send.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class XiaomiKcpServerLink : IAsyncDisposable
{
    readonly Socket _socket;
    readonly IKcpTransport<KcpConversation> _transport;
    readonly KcpConversation _conversation;
    readonly SemaphoreSlim _send = new(1, 1);

    XiaomiKcpServerLink(
        Socket socket, IKcpTransport<KcpConversation> transport,
        KcpConversation conversation)
    {
        _socket = socket;
        _transport = transport;
        _conversation = conversation;
    }

    internal static async Task<XiaomiKcpServerLink> StartAsync(
        Socket socket, IPAddress expectedPeerIp, CancellationToken cancellationToken)
    {
        var buffer = new byte[65_535];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        SocketReceiveFromResult result;
        do
        {
            result = await socket.ReceiveFromAsync(
                buffer, SocketFlags.None, any, cancellationToken);
        }
        while (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(expectedPeerIp));

        var remote = result.RemoteEndPoint;
        var first = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
        socket.Connect(remote);
        var options = new KcpConversationOptions
        {
            SendWindow = 4096,
            ReceiveWindow = 4096,
            RemoteReceiveWindow = 4096,
            UpdateInterval = 10,
            NoDelay = true,
            FastResend = 2,
            DisableCongestionControl = true,
            SendQueueSize = 4096,
            ReceiveQueueSize = 4096,
        };
        var transport = KcpSocketTransport.CreateConversation(
            socket, remote, unchecked((int)0x12345678), options);
        transport.Start();
        var conversation = transport.Connection;
        var link = new XiaomiKcpServerLink(socket, transport, conversation);
        try
        {
            await conversation.InputPakcetAsync(first, cancellationToken);
            return link;
        }
        catch
        {
            await link.DisposeAsync();
            throw;
        }
    }

    internal async Task SendAsync(
        ReadOnlyMemory<byte> packet, CancellationToken cancellationToken, bool waitForAck = true)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (!await _conversation.SendAsync(packet, cancellationToken) ||
                waitForAck && !await _conversation.FlushAsync(cancellationToken))
                throw new IOException("Xiaomi media KCP transport is closed");
        }
        finally { _send.Release(); }
    }

    internal async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var result = await _conversation.WaitToReceiveAsync(cancellationToken)
            .AsTask().WaitAsync(cancellationToken);
        if (result.TransportClosed)
            throw new IOException("Xiaomi media KCP transport is closed");
        var packet = new byte[result.BytesReceived];
        var received = await _conversation.ReceiveAsync(packet, cancellationToken);
        if (received.TransportClosed)
            throw new IOException("Xiaomi media KCP transport is closed");
        return packet.AsSpan(0, received.BytesReceived).ToArray();
    }

    public ValueTask DisposeAsync()
    {
        _conversation.Dispose();
        _transport.Dispose();
        _socket.Dispose();
        _send.Dispose();
        return ValueTask.CompletedTask;
    }
}
