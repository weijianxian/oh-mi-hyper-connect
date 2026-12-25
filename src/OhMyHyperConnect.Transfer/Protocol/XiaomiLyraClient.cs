// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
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
    readonly Lock _channelsGate = new();
    readonly Dictionary<uint, XiaomiLogical> _logicals = [];
    readonly Channel<LogicalDecoded> _fileRequests = Channel.CreateBounded<LogicalDecoded>(1);
    readonly TaskCompletionSource _networkReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? _receiveLoop;
    Task? _heartbeat;
    long _lastReceived;
    NetworkDevice _ownDevice = new();
    XiaomiLogical? _networking;
    string _peerShort = "";
    int _peerType;
    int _nextLocal = 1;
    ulong _authExchangeId;

    internal CancellationToken Disconnected => _lifecycle.Token;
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

        _lastReceived = Environment.TickCount64;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_lifecycle.Token));
        _ownDevice = XiaomiLyraProtocol.BuildNetworkDevice(
            _account, _deviceName, _localIp.ToString(), _primary.LocalPort,
            _publishReceive);
        _networking = await OpenLogicalAsync(
            XiaomiLyraProtocol.NetworkingService, XiaomiLyraProtocol.PairTrust, [],
            cancellationToken);
        await SendNetworkingAsync(0, XiaomiLyraProtocol.EncodeNetworkingSync(1, _ownDevice), cancellationToken);
        await _networkReady.Task.WaitAsync(cancellationToken);
        _heartbeat = HeartbeatAsync(_lifecycle.Token);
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
        XiaomiLogical logical;
        lock (_channelsGate)
        {
            var local = AllocateLocal();
            uint id;
            do
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
            }
            while (id == 0 || _logicals.ContainsKey(id));
            logical = new XiaomiLogical(local, id, service, trust, userData);
            _logicals.Add(logical.Full, logical);
        }
        try
        {
            await AuthenticateOutgoingAsync(logical, cancellationToken);
            return logical;
        }
        catch
        {
            await TryCloseLogicalAsync(logical);
            throw;
        }
    }

    async Task AuthenticateOutgoingAsync(XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodeServiceSync(
            logical.Local, logical.Full, logical.Service, logical.Trust, 30_000,
            _account.Uid);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycle.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds + 15));
        await _primary.SendAsync(sync, timeout.Token);
        while (true)
        {
            var packet = await logical.ReadAsync(timeout.Token);
            var meshKind = packet[0] >> 3;
            if (meshKind != 2) continue;
            var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
            var clear = decoded.Encrypted
                ? logical.Auth?.Decrypt(decoded.Body.Span) ?? throw new InvalidDataException("未认证的设备通道。")
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);

            // mi-hyperconnect-lite 5aeb69f (MIT) actor/logical.rs。手机的 local 是我们发包的
            // 目标槽位，remote 通常是电脑自己的槽位。认证后只允许加密的服务确认更新路由。
            if ((body.Kind == 5 && logical.Phase == 0) || (body.Kind == 6 && logical.Phase == 1) ||
                (body.Kind is 2 or 3 && decoded.Encrypted && logical.Phase == 2))
            {
                if (decoded.Local != 0) logical.Remote = decoded.Local;
                else if (logical.Remote == 0) logical.Remote = decoded.Remote;
            }

            if (body.Kind == 5 && logical.Phase == 0)
            {
                logical.Auth = new XiaomiLyraAuth(_account, _peerType, _peerShort);
                await _primary.SendAsync(
                    XiaomiLyraProtocol.EncodeAuthExchange(
                        logical.Local, logical.Remote, logical.Full,
                        logical.Auth.ClientNotify(), Interlocked.Increment(ref _authExchangeId)), timeout.Token);
                logical.Phase = 1;
                continue;
            }
            if (body.Kind == 6 && logical.Phase == 1 && body.Auth is { } auth)
            {
                var authResponse = logical.Auth?.Handle(auth.Payload.Span);
                if (authResponse is { Length: > 0 })
                {
                    await _primary.SendAsync(
                        XiaomiLyraProtocol.EncodeAuthExchange(
                            logical.Local, logical.Remote, logical.Full, authResponse,
                            auth.HasKind ? auth.Kind : null),
                        timeout.Token);
                }
                if (logical.Auth?.Complete == true)
                {
                    if (_networking is not null && logical.Auth.PeerFullId != PeerFullId)
                        throw new InvalidDataException("逻辑通道与已认证设备不匹配。");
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
            if (body.Kind is 2 or 3 && logical.Phase == 2 && !decoded.Encrypted)
                throw new InvalidDataException("服务确认帧未加密。");
            if (body.Kind == 3 && logical.Phase == 2)
            {
                // 有的设备仅发送加密的 Kind=3，省略成功状态及空的 Ack 子消息。
                if (body.Ack?.StatusCode > 0)
                    throw new IOException($"Xiaomi phone rejected {logical.Service} ({body.Ack.StatusCode})");
                logical.Phase = 3;
                return;
            }
            if (body.Kind == 2 && logical.Phase == 2 && body.ServiceResponse is { } response)
            {
                if (response.Status != 0)
                    throw new IOException(
                        $"Xiaomi phone rejected {logical.Service} ({response.Status})");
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
                return;
            }
            if (body.Kind == 4)
                throw new IOException("Xiaomi phone closed the logical channel");
        }
    }

    Task SendNetworkingAsync(byte module, byte[] data, CancellationToken cancellationToken)
    {
        var network = _networking ?? throw new IOException("设备尚未连接。");
        var payload = new byte[data.Length + 1];
        payload[0] = module;
        data.CopyTo(payload, 1);
        var encrypted = network.Auth!.Encrypt(payload);
        return _primary.SendAsync(
            XiaomiLyraProtocol.EncodeNetworkingData(network.Remote, true, encrypted), cancellationToken);
    }

    void UpdatePeer(NetworkDevice device)
    {
        PeerName = device.Name.Trim();
        UpdateClipboardCapability(device);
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

    // 一个物理连接只有一个读取者，服务握手按完整 ID 路由，SDK 控制帧按本地槽位路由。
    async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                var packet = await _primary.ReceiveAsync(cancellationToken);
                _lastReceived = Environment.TickCount64;
                switch (packet[0] >> 3)
                {
                    case 1:
                        await HandlePhysicalAsync(XiaomiLyraProtocol.DecodePhysical(packet), cancellationToken);
                        break;
                    case 2:
                        RouteLogical(packet);
                        break;
                    case 4 or 5:
                        await RouteDataAsync(packet, cancellationToken);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { failure = error; }
        finally
        {
            _networkReady.TrySetCanceled();
            _fileRequests.Writer.TryComplete(failure);
            lock (_channelsGate)
            {
                foreach (var logical in _logicals.Values) logical.Complete();
            }
            await _lifecycle.CancelAsync();
            await _incomingCastTask;
        }
    }

    void RouteLogical(byte[] packet)
    {
        var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
        lock (_channelsGate)
        {
            if (_logicals.TryGetValue(decoded.Full, out var logical))
            {
                if (logical.Phase < 3)
                {
                    logical.Enqueue(packet);
                    return;
                }

                var clear = decoded.Encrypted
                    ? logical.Auth!.Decrypt(decoded.Body.Span) : decoded.Body.ToArray();
                var control = LogicalInner.Parser.ParseFrom(clear);
                // QuickConnect 和早到的 CAST 端口请求都可能先于最终服务 ACK。
                if (control.Kind == 4 || (decoded.Encrypted && control.Kind == 3 && control.Ack?.StatusCode > 0))
                {
                    if (logical == _networking) throw new IOException("设备已结束连接。");
                    logical.Complete();
                }
                return;
            }
        }

        if (decoded.Encrypted || decoded.Full == 0) return;
        var body = LogicalInner.Parser.ParseFrom(decoded.Body.Span);
        if (body.Kind != 5 || body.Sync is not { } sync) return;
        if (_publishReceive && sync.Service is (XiaomiLyraProtocol.PcShareTransferService
            or XiaomiLyraProtocol.ShareTransferService))
            _fileRequests.Writer.TryWrite(decoded);
        else if (sync.Service == XiaomiLyraProtocol.PcClipboardService)
            _clipboard?.Requests.Writer.TryWrite(decoded);
        else if (sync.Service == XiaomiLyraProtocol.CastService)
            TryAcceptIncomingCast(decoded, sync);
    }

    async Task RouteDataAsync(byte[] packet, CancellationToken cancellationToken)
    {
        if (DecodeDataPacket(packet) is not { } data) return;
        XiaomiLogical? logical;
        lock (_channelsGate)
        {
            logical = _logicals.Values.FirstOrDefault(item => item.Local == data.Value.Slot);
        }
        if (logical is null) return;
        if (logical != _networking)
        {
            if (data.Kind == 5) logical.Enqueue(packet);
            return;
        }

        var clear = logical.Auth!.Decrypt(data.Value.Payload);
        if (clear.Length < 2) return;
        if (clear[0] == 1)
        {
            _clipboard?.Topics.Writer.TryWrite(clear[1..]);
            return;
        }
        if (clear[0] != 0) return;
        var message = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
        if (message.Kind == 1 && message.Sync is { } sync)
        {
            if (sync.Device is not null) UpdatePeer(sync.Device);
            var reply = XiaomiLyraProtocol.EncodeNetworkingReply(0, checked((uint)sync.Version), _ownDevice);
            await SendNetworkingAsync(0, reply, cancellationToken);
        }
        else if (message.Kind == 2 && message.Reply is { } response)
        {
            if (response.Status != 0) throw new IOException("设备拒绝同步服务列表。");
            if (response.Device is not null) UpdatePeer(response.Device);
            _networkReady.TrySetResult();
        }
    }

    async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (Environment.TickCount64 - _lastReceived >= 60_000) break;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(NetworkTimeoutSeconds));
                var heartbeat = new PhysicalFrameInner
                {
                    Kind = 4,
                    Heartbeat = new PhysicalHeartbeat { UptimeMs = (ulong)Environment.TickCount64, Status = 1 },
                };
                await _primary.SendAsync(XiaomiLyraProtocol.Mesh(1, new PhysicalOuter
                {
                    Envelope = new PhysicalEnvelope { Frame = heartbeat },
                }.ToByteArray()), timeout.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
        finally { await _lifecycle.CancelAsync(); }
    }

    // 媒体通道随所属逻辑通道关闭。释放一个服务时，其他服务继续使用主连接。
    sealed class ServiceChannel(
        XiaomiLyraClient owner, XiaomiLogical logical, IXiaomiMediaChannel media) : IXiaomiMediaChannel
    {
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, logical.Closed);
            await media.SendAsync(data, request.Token, waitForAck);
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, logical.Closed);
            return await media.ReceiveAsync(request.Token);
        }

        public async ValueTask DisposeAsync()
        {
            try { await media.DisposeAsync(); }
            finally { await owner.TryCloseLogicalAsync(logical); }
        }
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
        lock (_channelsGate)
        {
            if (_logicals.Remove(logical.Full)) logical.Dispose();
        }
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
        if (_heartbeat != null) await _heartbeat;
        await _primary.DisposeAsync();
        foreach (var logical in _logicals.Values) logical.Dispose();
        _lifecycle.Dispose();
    }
}

internal sealed class XiaomiLogical(
    byte local, uint full, string service, uint trust, byte[] userData) : IDisposable
{
    readonly Channel<byte[]> _control = Channel.CreateBounded<byte[]>(32);
    readonly CancellationTokenSource _closed = new();

    internal CancellationToken Closed => _closed.Token;
    internal byte Local { get; } = local;
    internal byte Remote { get; set; }
    internal uint Full { get; } = full;
    internal string Service { get; } = service;
    internal uint Trust { get; } = trust;
    internal byte[] UserData { get; } = userData;
    internal XiaomiLyraAuth? Auth { get; set; }
    internal volatile int Phase;
    internal PeerPortRequest? QuickPort { get; set; }

    internal void Enqueue(byte[] packet)
    {
        if (!_control.Writer.TryWrite(packet)) Complete();
    }

    internal async Task<byte[]> ReadAsync(CancellationToken token)
    {
        try { return await _control.Reader.ReadAsync(token); }
        catch (ChannelClosedException) { throw new IOException("设备通道已关闭。"); }
    }

    internal void Complete()
    {
        if (_control.Writer.TryComplete()) _closed.Cancel();
    }

    public void Dispose()
    {
        Complete();
        Auth?.Dispose();
        _closed.Dispose();
    }
}
