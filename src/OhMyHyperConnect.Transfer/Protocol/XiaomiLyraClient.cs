// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Transfers;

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
    readonly SemaphoreSlim _serviceSync = new(1, 1);
    readonly Dictionary<uint, XiaomiLogical> _logicals = [];
    readonly Channel<LogicalDecoded> _fileRequests = Channel.CreateBounded<LogicalDecoded>(1);
    readonly TaskCompletionSource _networkReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? _receiveLoop;
    Task? _heartbeat;
    long _lastReceived;
    volatile NetworkDevice _ownDevice = new();
    XiaomiLogical? _networking;
    string _peerShort = "";
    int _peerType;
    int _nextLocal = 1;
    ulong _authExchangeId;

    internal CancellationToken Disconnected => _lifecycle.Token;
    internal string PeerFullId => _networking?.Auth?.PeerFullId
        ?? throw new InvalidOperationException("设备尚未通过认证。");
    internal string PeerName { get; private set; } = "";
    internal string PeerRegion { get; private set; } = "";
    internal DeviceReconnectHint? ReconnectHint { get; private set; }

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
        CancellationToken cancellationToken = default, bool publishReceive = false, string? adapterId = null,
        TransferDevice? reconnect = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        if (reconnect != null && (!publishReceive || reconnect.ReconnectHint == null ||
            reconnect.StableId.Length <= 8 || !reconnect.StableId.All(Uri.IsHexDigit)))
            throw new TransferDeviceUnavailableException();
        // 固定本次认证的地址对。WFD、SDK 媒体和文件通道均沿用这对地址。
        var (localIp, route, hasWireless) = XiaomiLyraDiscovery.ResolveRoute(endpoint, adapterId, reconnect?.ReconnectHint);
        cancellationToken.ThrowIfCancellationRequested();
        var link = new XiaomiKcpLink(localIp, endpoint.Address, endpoint.Port);
        var client = new XiaomiLyraClient(
            account, endpoint, deviceName, localIp, link, publishReceive);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(reconnect == null ? 60 : 8));
            MediaTrace.Log.Packet($"Connection start receive={publishReceive} cached={reconnect != null}");
            await client.HandshakeAsync(reconnect?.StableId, hasWireless && !publishReceive, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (publishReceive && route != null && client._peerType is 1 or 2)
            {
                XiaomiLyraDiscovery.ResolveRoute(endpoint, adapterId, route);
                client.ReconnectHint = route with { VerifiedAt = DateTimeOffset.UtcNow };
            }
            MediaTrace.Log.Packet($"Connection ready receive={publishReceive} cached={reconnect != null} " +
                $"elapsedMs={(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
            return client;
        }
        catch (Exception error)
        {
            MediaTrace.Log.Packet($"Connection failed receive={publishReceive} cached={reconnect != null} " +
                $"physical={client._peerShort.Length > 0} authenticated={client._networking?.Auth?.Complete == true} " +
                $"cancelled={cancellationToken.IsCancellationRequested} " +
                $"elapsedMs={(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds} error={error.GetType().Name}");
            await client.DisposeAsync();
            throw;
        }
    }

    async Task HandshakeAsync(string? expectedId, bool hasWireless, CancellationToken cancellationToken)
    {
        var sync = XiaomiLyraProtocol.EncodePhysicalSync(
            _deviceName, _account.ShortId, _account.AccountId,
            (uint)_account.DeviceType, XiaomiLyraProtocol.MediumLan,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), hasWireless);
        MediaTrace.Log.Packet($"Physical -> SYNC receive={_publishReceive} wifi={hasWireless} medium={XiaomiLyraProtocol.MediumLan}");
        await _primary.SendAsync(sync, cancellationToken);
        var reply = await WaitPhysicalSyncAsync(cancellationToken);
        var peer = reply.Device
            ?? throw new InvalidDataException("Xiaomi phone physical reply has no device identity");
        _peerShort = Encoding.UTF8.GetString(peer.ShortId.Span);
        if (_peerShort.Length != 8 || !_peerShort.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid Xiaomi device identifier");
        _peerType = checked((int)peer.DeviceType);
        if (expectedId != null && (_peerType is not (1 or 2) ||
            !expectedId.StartsWith(_peerShort, StringComparison.OrdinalIgnoreCase)))
            throw new TransferDeviceUnavailableException();

        _lastReceived = Environment.TickCount64;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_lifecycle.Token));
        _ownDevice = XiaomiLyraProtocol.BuildNetworkDevice(
            _account, _deviceName, _localIp.ToString(), _primary.LocalPort,
            _publishReceive, hasWireless);
        _networking = await OpenLogicalAsync(
            XiaomiLyraProtocol.NetworkingService, XiaomiLyraProtocol.PairTrust, [],
            cancellationToken);
        // 同一账号下也可能发生 DHCP 复用。通过证书确认完整身份后，才能同步本机服务。
        if (expectedId != null && PeerFullId != expectedId) throw new TransferDeviceUnavailableException();
        await SendDeviceInfoAsync(cancellationToken);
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

    // 每次建链失败先释放该通道，业务请求在建链成功后只发一次。
    private static async Task<T> OpenWithTrustAsync<T>(string service, uint[] levels,
        Func<uint, CancellationToken, Task<T>> open, CancellationToken token)
    {
        const ulong trustMismatch = 52019;
        for (int index = 0; ; index++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await open(levels[index], token);
            }
            catch (XiaomiServiceRejectedException error) when (error.Service == service)
            {
                MediaTrace.Log.Service(service, $"rejected trust={levels[index]} status={error.Status}");
                if (error.Status != trustMismatch || index + 1 >= levels.Length) throw;
            }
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
            MediaTrace.Log.Service(service, $"-> SYNC trust={trust} local={logical.Local}");
            await AuthenticateOutgoingAsync(logical, cancellationToken);
            MediaTrace.Log.Service(service, $"authenticated remote={logical.Remote}");
            return logical;
        }
        catch
        {
            await TryCloseLogicalAsync(logical);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    async Task AuthenticateOutgoingAsync(XiaomiLogical logical, CancellationToken cancellationToken)
    {
        // 手机请求 Wi-Fi Direct 后由电脑接回同网 CAST，使用显式 WLAN 介质和 10 秒协商窗口。
        var lanCast = logical.Service == XiaomiLyraProtocol.CastService && logical.Trust == XiaomiLyraProtocol.CastTrust;
        var timeoutMs = lanCast ? 10_000u : 30_000u;
        var sync = XiaomiLyraProtocol.EncodeServiceSync(
            logical.Local, logical.Full, logical.Service, logical.Trust, timeoutMs,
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
            if (!decoded.Encrypted && !logical.MatchesRoute(decoded, allowZeroSlots: logical.Phase < 2)) continue;
            var clear = decoded.Encrypted
                ? logical.Auth?.Decrypt(decoded.Body.Span) ?? throw new InvalidDataException("未认证的设备通道。")
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);

            // 手机可直接拒绝子通道的 Sync，也可在交换或服务请求后拒绝。
            // 明文失败只用于结束当前尝试，必须能定位到匹配的双方槽位。
            var status = RejectionStatus(body, decoded.Encrypted);
            MediaTrace.Log.Service(logical.Service,
                $"<- kind={body.Kind} status={status} encrypted={decoded.Encrypted} local={decoded.Local} remote={decoded.Remote}");
            if (status != 0 && (decoded.Encrypted || body.Kind == 4 || _networking?.Auth?.Complete == true))
            {
                if (!logical.MatchesRoute(decoded)) continue;
                logical.Remote = decoded.Local; // 首次 Sync 即被拒绝时，供清理帧使用。
                throw new XiaomiServiceRejectedException(logical.Service, status);
            }
            if (body.Kind is 2 or 3 && !decoded.Encrypted)
            {
                if (!logical.MatchesRoute(decoded)) continue;
                throw new InvalidDataException("服务确认帧未加密。");
            }

            if (body.Kind == 5 && logical.Phase == 0 && body.Sync != null)
            {
                // 旧版 Sync 可能省略槽位。回包可借用 remote，但只有对端的 local 能绑定后续认证。
                logical.Remote = decoded.Local;
                logical.Auth = new XiaomiLyraAuth(_account, _peerType, _peerShort);
                await _primary.SendAsync(
                    XiaomiLyraProtocol.EncodeAuthExchange(
                        logical.Local, logical.Remote != 0 ? logical.Remote : decoded.Remote, logical.Full,
                        logical.Auth.ClientNotify(), Interlocked.Increment(ref _authExchangeId)), timeout.Token);
                logical.Phase = 1;
                continue;
            }
            if (body.Kind == 6 && logical.Phase == 1 && body.Auth is { } auth)
            {
                var authResponse = logical.Auth!.Handle(auth.Payload.Span);
                if (logical.Auth.Complete && _networking is not null && logical.Auth.PeerFullId != PeerFullId)
                    throw new InvalidDataException("逻辑通道与已认证设备不匹配。");
                if (decoded.Local != 0) logical.Remote = decoded.Local;
                var target = logical.Remote != 0 ? logical.Remote : decoded.Remote;
                if (authResponse is { Length: > 0 })
                {
                    await _primary.SendAsync(
                        XiaomiLyraProtocol.EncodeAuthExchange(
                            logical.Local, target, logical.Full, authResponse,
                            auth.HasKind ? auth.Kind : null),
                        timeout.Token);
                }
                if (logical.Auth.Complete)
                {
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
                            TimeoutMs = timeoutMs,
                            Flag = 1,
                        },
                    };
                    if (lanCast) request.ServiceRequest.Medium = XiaomiLyraProtocol.MediumLan;
                    var encrypted = logical.Auth.Encrypt(request.ToByteArray());
                    await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                        logical.Local, target, logical.Full, true, encrypted),
                        timeout.Token);
                    logical.Phase = 2;
                }
                continue;
            }
            if (body.Kind == 4) throw new IOException("Xiaomi phone closed the logical channel");
            // 认证后只允许有效的加密确认更新目标槽位。成功的 Kind=3 可省略 Ack 子消息。
            bool confirmed = body.Kind == 3 || body.Kind == 2 && body.ServiceResponse != null;
            if (logical.Phase != 2 || !confirmed) continue;
            if (decoded.Local != 0) logical.Remote = decoded.Local;
            else if (logical.Remote == 0) logical.Remote = decoded.Remote;
            if (body.Kind == 2)
            {
                var ack = logical.Auth!.Encrypt(
                    new LogicalInner
                    {
                        Kind = 3,
                        Ack = new LogicalAck(),
                    }.ToByteArray());
                await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    logical.Local, logical.Remote, logical.Full, true, ack),
                    timeout.Token);
            }
            logical.Phase = 3;
            return;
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

    async Task SendDeviceInfoAsync(CancellationToken token, uint? replyVersion = null)
    {
        // 等轮到本次发送后再读取快照，避免并发的剪贴板查询或同步应答回滚通知服务版本。
        await _serviceSync.WaitAsync(token);
        try
        {
            var frame = replyVersion is { } version
                ? XiaomiLyraProtocol.EncodeNetworkingReply(0, version, _ownDevice)
                : XiaomiLyraProtocol.EncodeNetworkingSync(1, _ownDevice);
            await SendNetworkingAsync(0, frame, token);
        }
        finally { _serviceSync.Release(); }
    }

    bool UpdatePeer(NetworkDevice device)
    {
        PeerName = device.Name.Trim();
        bool regionChanged = !string.Equals(PeerRegion, device.Region, StringComparison.Ordinal);
        PeerRegion = device.Region;
        UpdateClipboardCapability(device);
        UpdateCameraCapability(device);
        UpdatePowerCapability(device);
        UpdateLocalRingCapability(device);
        UpdateNotificationRpcCapability(device);
        _assistantPhone = XiaomiAssistantProtocol.PhoneId(device, PeerFullId);
        if (!_publishReceive && MediaTrace.Log.IsEnabled())
        {
            foreach (var service in device.Services)
            {
                if (service.App == "com.milink.service" && service.Name is
                    "DistributedFile" or "DistributedFileServer" or "NotificationTrans" or XiaomiMessageCenter.Notifications)
                    MediaTrace.Log.Packet($"Peer <- {service.Name} status={service.Status} bytes={service.Data.Length}");
            }
            MediaTrace.Log.Packet($"Peer <- notificationRpc={_notificationRpcAvailable} assistant={_assistantPhone != null} shared={_powerAvailable}");
        }
        return regionChanged;
    }

    // 手机只在 PC 的 region 与其一致时确认 shared_channel。参考 HyperClix actor/logical.rs，
    // 本机未配置区域时采用已认证手机通告的 region，更新自己的设备快照后立即重发。
    bool LearnRegion(bool peerRegionChanged)
    {
        string region = PeerRegion;
        if (!peerRegionChanged || region.Length is 0 or > 8) return false;
        lock (_channelsGate)
        {
            if (_ownDevice.Region == region) return false;
            var device = _ownDevice.Clone();
            device.Region = region;
            device.ServiceVersion = Math.Max(
                device.ServiceVersion + 1, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _ownDevice = device;
            return true;
        }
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
            Task notificationRpc;
            lock (_channelsGate)
            {
                foreach (var logical in _logicals.Values) logical.Complete();
                notificationRpc = _notificationRpc?.Work ?? Task.CompletedTask;
            }
            await _lifecycle.CancelAsync();
            await notificationRpc;
            await _incomingCastTask;
        }
    }

    void RouteLogical(byte[] packet)
    {
        if (XiaomiLyraProtocol.TryDecodeLogical(packet) is not { } decoded) return;
        lock (_channelsGate)
        {
            if (_logicals.TryGetValue(decoded.Full, out var logical))
            {
                if (logical.Phase < 3)
                {
                    logical.Enqueue(packet);
                    return;
                }

                HandleLogicalControl(logical, decoded);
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
        else if (!body.HasUpgrade && XiaomiNotificationRpc.IsService(sync.Service))
            TryAcceptIncomingNotificationRpc(decoded, sync);
        else if (sync.Service == XiaomiLyraProtocol.SharedChannelService)
            TryAcceptIncomingLocalRing(decoded, sync);
        else if (sync.Service is XiaomiCameraHardware.MetadataService or XiaomiCameraHardware.PeerService)
            TryAcceptIncomingCamera(decoded, sync);
        else if (_networking?.Auth?.Complete == true)
            MediaTrace.Log.Packet($"Lyra unhandled SYNC receive={_publishReceive} trust={sync.Trust} upgrade={body.HasUpgrade}");
    }

    private static ulong RejectionStatus(LogicalInner control, bool encrypted) => control.Kind switch
    {
        2 => control.ServiceResponse?.Status ?? 0,
        3 when encrypted => control.Ack?.StatusCode ?? 0,
        4 => control.Close?.Reason ?? 0,
        _ => 0
    };

    void HandleLogicalControl(XiaomiLogical logical, LogicalDecoded decoded)
    {
        if (!decoded.Encrypted && !logical.MatchesRoute(decoded)) return;
        var clear = decoded.Encrypted
            ? logical.Auth!.Decrypt(decoded.Body.Span) : decoded.Body.ToArray();
        var control = LogicalInner.Parser.ParseFrom(clear);
        if (logical.Service == XiaomiLyraProtocol.CastService)
            MediaTrace.Log.Packet($"CAST control <- kind={control.Kind} encrypted={decoded.Encrypted} " +
                $"upgrade={control.HasUpgrade} status={RejectionStatus(control, decoded.Encrypted)}");
        // QuickConnect 和早到的 CAST 端口请求都可能先于最终服务 ACK。
        var status = RejectionStatus(control, decoded.Encrypted);
        if (control.Kind != 4 && (!decoded.Encrypted || status == 0)) return;
        if (status != 0 && !logical.MatchesRoute(decoded)) return;
        if (logical == _networking) throw new IOException("设备已结束连接。");
        logical.Complete(status == 0 ? null : new XiaomiServiceRejectedException(logical.Service, status));
    }

    async Task RouteDataAsync(byte[] packet, CancellationToken cancellationToken)
    {
        if (DecodeDataPacket(packet) is not { } data) return;
        if (TryRouteCameraMetadata(data)) return;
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

        // Networking 必须使用当前认证通道。其他 SDK 业务的明文端口应答不能在此解析。
        if (!data.Value.Encrypted) return;
        var clear = logical.Auth!.Decrypt(data.Value.Payload);
        if (clear.Length < 2) return;
        if (clear[0] == 1)
        {
            RouteMessageCenter(clear.AsSpan(1));
            return;
        }
        if (clear[0] != 0) return;
        var message = NetworkingEnvelope.Parser.ParseFrom(clear.AsSpan(1));
        TraceAssistantServices(logical, message);
        UpdateDeviceStatus(clear.AsSpan(1));
        if (message.Kind == 1 && message.Sync is { } sync)
        {
            if (sync.Device is not null && LearnRegion(UpdatePeer(sync.Device)))
                await SendDeviceInfoAsync(cancellationToken);
            await SendDeviceInfoAsync(cancellationToken, checked((uint)sync.Version));
        }
        else if (message.Kind == 2 && message.Reply is { } response)
        {
            if (response.Status != 0) throw new IOException("设备拒绝同步服务列表。");
            if (response.Device is not null && LearnRegion(UpdatePeer(response.Device)))
                await SendDeviceInfoAsync(cancellationToken);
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
    sealed partial class ServiceChannel(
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
        finally { DropLogical(logical); }
    }

    private void DropLogical(XiaomiLogical logical)
    {
        lock (_channelsGate)
        {
            if (_logicals.GetValueOrDefault(logical.Full) == logical)
            {
                _logicals.Remove(logical.Full);
                logical.Dispose();
            }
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
        _serviceSync.Dispose();
        foreach (var logical in _logicals.Values) logical.Dispose();
        _lifecycle.Dispose();
    }
}

internal sealed class XiaomiLogical(
    byte local, uint full, string service, uint trust, byte[] userData) : IDisposable
{
    readonly Channel<byte[]> _control = Channel.CreateBounded<byte[]>(32);
    readonly CancellationTokenSource _closed = new();
    int _completed;
    Exception? _closeReason;

    internal CancellationToken Closed => _closed.Token;
    internal XiaomiServiceRejectedException? Rejection => _closeReason as XiaomiServiceRejectedException;
    internal byte Local { get; } = local;
    internal byte Remote { get; set; }
    internal uint Full { get; } = full;
    internal string Service { get; } = service;
    internal uint Trust { get; } = trust;
    internal byte[] UserData { get; } = userData;
    internal XiaomiLyraAuth? Auth { get; set; }
    internal volatile int Phase;
    internal PeerPortRequest? QuickPort { get; set; }

    internal bool MatchesRoute(LogicalDecoded frame, bool allowZeroSlots = false)
    {
        if (frame.Full != Full) return false;
        // mi-hyperconnect-lite actor/receive/logical.rs。认证后连无原因的明文 Close 也须匹配双方槽位。
        if (Auth?.Complete == true)
            return Remote != 0 && frame.Local == Remote && frame.Remote == Local;
        if (frame.Remote != Local && !(allowZeroSlots && frame.Remote == 0)) return false;
        return Remote == 0 ? allowZeroSlots || frame.Local != 0 : frame.Local == Remote;
    }

    internal void Enqueue(byte[] packet)
    {
        if (!_control.Writer.TryWrite(packet)) Complete();
    }

    internal async Task<byte[]> ReadAsync(CancellationToken token)
    {
        try
        {
            return await _control.Reader.ReadAsync(token);
        }
        catch (ChannelClosedException)
        {
            throw _closeReason is { } reason
                ? new IOException(reason.Message, reason)
                : new IOException("设备通道已关闭。");
        }
    }

    internal void Complete(Exception? reason = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        // 唤醒等待读取和等待取消的任务前，先发布同一个终止原因。
        _closeReason = reason;
        _control.Writer.TryComplete();
        _closed.Cancel();
    }

    public void Dispose()
    {
        Complete();
        Auth?.Dispose();
        _closed.Dispose();
    }
}
