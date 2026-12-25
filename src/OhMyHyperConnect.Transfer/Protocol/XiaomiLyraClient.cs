// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient : IAsyncDisposable
{
    const int NetworkTimeoutSeconds = 20;

    readonly XiaomiLyraAccount _account;
    readonly IPEndPoint _endpoint;
    readonly string _deviceName;
    readonly IPAddress _localIp;
    readonly XiaomiKcpLink _primary;
    readonly bool _publishReceive;
    readonly CancellationTokenSource _lifecycle = new();
    readonly ConcurrentDictionary<uint, XiaomiLogical> _logicals = new();
    readonly Channel<byte[]> _controlIncoming =
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });
    Task? _receiveLoop;
    NetworkDevice _ownDevice = new();
    XiaomiLogical? _networking;
    string _peerShort = "";
    int _peerType;
    int _nextLocal = 1;

    internal string PeerFullId => _networking?.Auth?.PeerFullId
        ?? throw new InvalidOperationException("设备尚未通过认证。");
    internal string PeerName { get; private set; } = "";

    XiaomiLyraClient(
        XiaomiLyraAccount account, IPEndPoint endpoint,
        string deviceName, IPAddress localIp, XiaomiKcpLink primary,
        bool publishReceive)
    {
        _account = account;
        _endpoint = endpoint;
        _deviceName = deviceName;
        _localIp = localIp;
        _primary = primary;
        _publishReceive = publishReceive;
    }

    internal static async Task<XiaomiLyraClient> ConnectAsync(
        XiaomiLyraAccount account, IPEndPoint endpoint,
        string deviceName,
        CancellationToken cancellationToken = default, bool publishReceive = false)
    {
        var localIp = XiaomiLyraDiscovery.FindLocalIp(endpoint.Address.ToString())
            ?? throw new IOException("No local IPv4 address is on the phone's network");
        var link = new XiaomiKcpLink(localIp, endpoint.Address, endpoint.Port);
        var client = new XiaomiLyraClient(
            account, endpoint, deviceName, localIp, link, publishReceive);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await client.HandshakeAsync(timeout.Token);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodePhysicalSync(
            _deviceName, _account.ShortId, _account.AccountId,
            (uint)_account.DeviceType, XiaomiLyraProtocol.MediumLan,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await _primary.SendAsync(sync, cancellationToken);
        var reply = await WaitPhysicalSyncAsync(cancellationToken);
        var peer = reply.Device
            ?? throw new InvalidDataException("Xiaomi phone physical reply has no device identity");
        _peerShort = Encoding.UTF8.GetString(peer.ShortId.Span);
        if (_peerShort.Length != 8 || !_peerShort.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid Xiaomi device identifier");
        _peerType = checked((int)peer.DeviceType);

        StartReceiveLoop();
        _ownDevice = XiaomiLyraProtocol.BuildNetworkDevice(
            _account, _deviceName, _localIp.ToString(), _primary.LocalPort,
            _publishReceive);
        _networking = await OpenLogicalAsync(
            XiaomiLyraProtocol.NetworkingService, XiaomiLyraProtocol.PairTrust, [],
            cancellationToken);
    }

    async Task<PhysicalSyncReply> WaitPhysicalSyncAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds));
        while (true)
        {
            var packet = await _primary.ReceiveAsync(timeout.Token);
            var decoded = XiaomiLyraProtocol.DecodePhysical(packet);
            if (decoded.SyncReply is { } reply) return reply;
            await HandlePhysicalAsync(decoded, cancellationToken);
        }
    }

    async Task HandlePhysicalAsync(
        PhysicalDecoded frame, CancellationToken cancellationToken)
    {
        if (frame.Heartbeat is { } heartbeat)
        {
            var ack = new PhysicalFrameInner
            {
                Id = 0,
                Kind = 5,
                HeartbeatAck = new PhysicalHeartbeatAck
                {
                    UptimeMs = (ulong)Environment.TickCount64,
                    RequestStatus = heartbeat.Status,
                    RequestUptimeMs = heartbeat.UptimeMs,
                    RequestField4 = 0,
                },
            };
            var packet = XiaomiLyraProtocol.Mesh(1, new PhysicalOuter
            {
                Envelope = new PhysicalEnvelope { Frame = ack },
            }.ToByteArray());
            await _primary.SendAsync(packet, cancellationToken);
        }
        else if (frame.Close is not null)
        {
            throw new IOException("Xiaomi phone closed the Lyra physical session");
        }
    }

    async Task<XiaomiLogical> OpenLogicalAsync(
        string service, uint trust, byte[] userData,
        CancellationToken cancellationToken)
    {
        var local = AllocateLocal();
        var full = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4));
        if (full == 0) full = 1;
        var logical = new XiaomiLogical(local, full, service, trust, userData);
        _logicals[full] = logical;
        var sync = XiaomiLyraProtocol.EncodeServiceSync(
            local, full, service, trust, (uint)TimeSpan.FromSeconds(30).TotalMilliseconds,
            _account.Uid);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds + 15));
        await _primary.SendAsync(sync, timeout.Token);
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(timeout.Token);
            var meshKind = packet[0] >> 3;
            if (meshKind != 2) continue;
            var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
            if (decoded.Full != full) continue;
            logical.Remote = decoded.Remote;
            logical.PeerLocal = decoded.Local;
            var clear = decoded.Encrypted
                ? logical.Auth!.Decrypt(decoded.Body.Span)
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);

            if (body.Kind == 5 && logical.Phase == 0)
            {
                logical.Auth = new XiaomiLyraAuth(_account, _peerType, _peerShort);
                await _primary.SendAsync(
                    XiaomiLyraProtocol.EncodeAuthExchange(
                        logical.Local, logical.Remote, logical.Full,
                        logical.Auth.ClientNotify()), timeout.Token);
                logical.Phase = 1;
                continue;
            }
            if (body.Kind == 6 && body.Auth is { } auth)
            {
                var authResponse = logical.Auth?.Handle(auth.Payload.Span);
                if (authResponse is { Length: > 0 })
                {
                    await _primary.SendAsync(
                        XiaomiLyraProtocol.EncodeAuthExchange(
                            logical.Local, logical.Remote, logical.Full, authResponse),
                        timeout.Token);
                }
                if (logical.Auth?.Complete == true && logical.Phase < 2)
                {
                    if (_networking is not null && logical.Auth.PeerFullId != PeerFullId)
                        throw new InvalidDataException("文件互传连接与已认证设备不匹配。");
                    var request = new LogicalInner
                    {
                        Kind = 1,
                        ServiceRequest = new ServiceRequest
                        {
                            Version = 1,
                            Service = logical.Service,
                            UserData = ByteString.CopyFrom(
                                XiaomiLyraProtocol.EncodeServiceRequestUserData(
                                    logical.Service, logical.UserData)),
                            Trust = logical.Trust,
                            TimeoutMs = (ulong)TimeSpan.FromSeconds(30).TotalMilliseconds,
                            Flag = 1,
                        },
                    };
                    var encrypted = logical.Auth.Encrypt(request.ToByteArray());
                    await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                        logical.Local, logical.Remote, logical.Full, true, encrypted),
                        timeout.Token);
                    logical.Phase = 2;
                }
                continue;
            }
            if (body.Kind == 2 && logical.Phase == 2 && body.ServiceResponse is { } response)
            {
                if (response.Status != 0)
                    throw new IOException(
                        $"Xiaomi phone rejected {service} ({response.Status})");
                var ack = logical.Auth!.Encrypt(
                    new LogicalInner
                    {
                        Kind = 3,
                        Ack = new LogicalAck(),
                    }.ToByteArray());
                await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    logical.Local, logical.Remote, logical.Full, true, ack),
                    timeout.Token);
                logical.Phase = 3;
                if (service == XiaomiLyraProtocol.NetworkingService)
                    await SyncNetworkingAsync(logical, timeout.Token);
                return logical;
            }
            if (body.Kind == 4)
                throw new IOException("Xiaomi phone closed the logical channel");
        }
    }

    async Task SyncNetworkingAsync(XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodeNetworkingSync(1, _ownDevice);
        var payload = new byte[sync.Length + 1];
        sync.CopyTo(payload, 1);
        payload[0] = 0;
        var encrypted = logical.Auth!.Encrypt(payload);
        await _primary.SendAsync(
            XiaomiLyraProtocol.EncodeNetworkingData(
                logical.Remote, true, encrypted), cancellationToken);
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(cancellationToken);
            var (kind, body) = XiaomiLyraProtocol.Unmesh(packet);
            if (kind is not (4 or 5)) continue;
            var offset = kind == 5 ? 2 : 1;
            if (body.Length <= offset || (kind == 4 && body[0] != logical.Local)) continue;
            byte[] clear;
            try { clear = logical.Auth.Decrypt(body.AsSpan(offset)); }
            catch (CryptographicException) when (kind == 5)
            {
                // SDK packets for other logical channels can arrive before sync completes.
                continue;
            }
            if (clear.Length < 2) continue;
            var message = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
            if (ApplyNetworkingReply(message)) return;
        }
    }

    bool ApplyNetworkingReply(NetworkingEnvelope message)
    {
        if (message.Kind != 2 || message.Reply is not { } reply) return false;
        if (reply.Status != 0)
            throw new IOException($"Xiaomi networking sync failed ({reply.Status})");
        if (reply.Device is { } device)
        {
            PeerName = device.Name.Trim();
            _peerShort = device.ShortId is { Length: >= 8 } shortId
                ? shortId[..8] : _peerShort;
            _peerType = checked((int)(device.DeviceType == 0
                ? (ulong)_peerType : device.DeviceType));
        }
        return true;
    }

    byte AllocateLocal()
    {
        for (var attempts = 0; attempts < 127; attempts++)
        {
            var local = (byte)_nextLocal;
            _nextLocal = _nextLocal >= 127 ? 1 : _nextLocal + 1;
            if (!_logicals.Values.Any(item => item.Local == local)) return local;
        }
        throw new InvalidOperationException("Too many Xiaomi logical channels");
    }

    async Task<byte[]> ReceiveControlPacketAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _controlIncoming.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException error)
        {
            throw new IOException("Lyra connection closed", error.InnerException);
        }
    }

    void StartReceiveLoop()
    {
        _receiveLoop ??= Task.Run(() => ReceiveLoopAsync(_lifecycle.Token));
    }

    async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var packet = await _primary.ReceiveAsync(cancellationToken);
                if ((packet[0] >> 3) == 1)
                {
                    await HandlePhysicalAsync(
                        XiaomiLyraProtocol.DecodePhysical(packet), cancellationToken);
                    continue;
                }
                if (await TryHandleNetworkingSyncAsync(
                        packet, cancellationToken))
                    continue;
                await _controlIncoming.Writer.WriteAsync(
                    packet, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { error = exception; }
        finally { _controlIncoming.Writer.TryComplete(error); }
    }

    async Task<bool> TryHandleNetworkingSyncAsync(
        byte[] packet, CancellationToken cancellationToken)
    {
        var logical = _networking;
        var meshKind = packet[0] >> 3;
        if (logical?.Auth?.Complete != true || meshKind is not (4 or 5))
            return false;
        var body = XiaomiLyraProtocol.Unmesh(packet).Payload;
        var encryptedOffset = meshKind == 5 ? 2 : 1;
        if (body.Length <= encryptedOffset) return false;

        byte[] clear;
        try { clear = logical.Auth.Decrypt(body.AsSpan(encryptedOffset)); }
        catch (CryptographicException)
        {
            return false;
        }
        if (clear.Length < 2)
        {
            return false;
        }
        if (clear[0] is not (0 or 1))
        {
            return false;
        }

        NetworkingEnvelope request;
        try
        {
            request = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
        if (request.Kind != 1 || request.Sync is not { } sync)
        {
            return false;
        }

        var reply = XiaomiLyraProtocol.EncodeNetworkingReply(
            0, checked((uint)sync.Version), _ownDevice);
        var payload = new byte[reply.Length + 1];
        reply.CopyTo(payload, 1);
        var encrypted = logical.Auth.Encrypt(payload);
        await _primary.SendAsync(
            meshKind == 5
                ? XiaomiLyraProtocol.EncodeSdkData(
                    body[0], true, encrypted)
                : XiaomiLyraProtocol.EncodeNetworkingData(
                    body[0], true, encrypted), cancellationToken);
        return true;
    }

    async Task TryCloseLogicalAsync(XiaomiLogical logical)
    {
        try
        {
            var close = XiaomiLyraProtocol.EncodeLogical(
                logical.Local, logical.Remote, logical.Full, false,
                new LogicalInner { Kind = 4, Close = new LogicalClose { Reason = 15001 } });
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _primary.SendAsync(close, shutdown.Token);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or
                                  SocketException or OperationCanceledException)
        {
        }
        if (_logicals.TryRemove(logical.Full, out _)) logical.Auth?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try { _lifecycle.Cancel(); }
        catch (ObjectDisposedException) { }
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop; }
            catch (Exception e) when (e is OperationCanceledException or IOException or
                                      ObjectDisposedException or SocketException)
            {
            }
        }
        await _primary.DisposeAsync();
        foreach (var logical in _logicals.Values) logical.Auth?.Dispose();
        _lifecycle.Dispose();
    }
}

internal sealed class XiaomiLogical(
    byte local, uint full, string service, uint trust, byte[] userData)
{
    internal byte Local { get; } = local;
    internal byte Remote { get; set; }
    internal byte PeerLocal { get; set; }
    internal uint Full { get; } = full;
    internal string Service { get; } = service;
    internal uint Trust { get; } = trust;
    internal byte[] UserData { get; } = userData;
    internal XiaomiLyraAuth? Auth { get; set; }
    internal int Phase { get; set; }
}
