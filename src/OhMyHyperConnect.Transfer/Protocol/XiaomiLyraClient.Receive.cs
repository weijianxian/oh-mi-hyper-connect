// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal Task<IReadOnlyList<string>> ReceiveFilesAsync(
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm,
        Action<TransferProgress> report, CancellationToken cancellationToken) =>
        ReceiveBatchAsync(ReceiveDestination.FromFolder(confirm), report, cancellationToken);

    internal async Task<IReadOnlyList<string>> ReceiveBatchAsync(
        Func<IReadOnlyList<TransferFile>, Task<ReceiveDestination?>> confirm,
        Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        await using var media = await AcceptMediaAsync(_fileRequests.Reader, cancellationToken);
        return await MiExpressTransfer.ReceiveBatchAsync(
            media, _localIp, _endpoint.Address, confirm, report, cancellationToken);
    }

    async Task<IXiaomiMediaChannel> AcceptMediaAsync(
        ChannelReader<LogicalDecoded> requests, CancellationToken token)
    {
        var first = await requests.ReadAsync(token);
        var sync = LogicalInner.Parser.ParseFrom(first.Body.Span).Sync;
        XiaomiLogical incoming;
        lock (_channelsGate)
        {
            incoming = RegisterIncoming(first, sync)
                ?? throw new InvalidDataException("收到重复的设备通道请求。");
        }
        return await AcceptMediaAsync(incoming, sync, token);
    }

    // 调用方持有 _channelsGate，先登记完整通道 ID，后续认证帧才能立即路由。
    private XiaomiLogical? RegisterIncoming(LogicalDecoded first, LogicalSync sync)
    {
        if (_logicals.ContainsKey(first.Full)) return null;
        var incoming = new XiaomiLogical(AllocateIncomingLocal(), first.Full, sync.Service, sync.Trust, [])
        {
            Remote = first.Local,
        };
        _logicals.Add(first.Full, incoming);
        return incoming;
    }

    private async Task<IXiaomiMediaChannel> AcceptMediaAsync(
        XiaomiLogical incoming, LogicalSync sync, CancellationToken token) =>
        await TryAcceptMediaAsync(incoming, sync, token) ??
            throw new InvalidDataException("该服务不支持请求的连接方式。");

    // 仅 CAST 明确请求切换至 Wi-Fi Direct 时，发送拒绝后释放子路由，由上层评估局域网投屏。
    private async Task<IXiaomiMediaChannel?> TryAcceptMediaAsync(
        XiaomiLogical incoming, LogicalSync sync, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, incoming.Closed);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            if (!await AuthenticateIncomingAsync(incoming, sync, timeout.Token))
            {
                DropLogical(incoming);
                return null;
            }
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var media = await AcceptIncomingMediaAsync(incoming, timeout.Token);
            return new ServiceChannel(this, incoming, media);
        }
        catch
        {
            incoming.QuickPort = null;
            await TryCloseLogicalAsync(incoming);
            throw;
        }
    }

    async Task<bool> AuthenticateIncomingAsync(
        XiaomiLogical incoming, LogicalSync sync, CancellationToken cancellationToken)
    {
        var notificationRpc = XiaomiNotificationRpc.IsService(incoming.Service);
        var trust = incoming.Service == XiaomiLyraProtocol.CastService || notificationRpc
            ? incoming.Trust : XiaomiLyraProtocol.PairTrust;
        await _primary.SendAsync(
            XiaomiLyraProtocol.EncodeServiceSyncReply(
                incoming.Local, incoming.Remote, incoming.Full, sync.Service, _account.Uid, trust),
            cancellationToken);
        if (incoming.Service == XiaomiLyraProtocol.CastService)
            MediaTrace.Log.Packet($"CAST -> SYNC trust={trust}");

        // QuickConnect 可能内嵌首个认证帧。只有经认证保护的请求才可开启媒体通道。
        var inline = sync.KeyIndex == 0 && !sync.Cache.IsEmpty
            ? LogicalInner.Parser.ParseFrom(sync.Cache) : null;
        var body = inline?.Kind == 6 ? inline : null;
        while (true)
        {
            var peerSlot = incoming.Remote;
            if (body is null)
            {
                var packet = await incoming.ReadAsync(cancellationToken);
                // 手机在收到服务接受后可能直接请求 CAST 端口，独立 ACK 更晚到达或省略。
                // 仅已完成设备认证和服务校验的通道能以加密的 SDK 请求继续握手。
                if (incoming.Service == XiaomiLyraProtocol.CastService && incoming.Phase == 2 &&
                    ReadEncryptedPortRequest(incoming, packet) is { } early)
                {
                    incoming.QuickPort = early;
                    MediaTrace.Log.Packet("CAST <- early PeerPortRequest");
                    incoming.Phase = 3;
                    return true;
                }
                if ((packet[0] >> 3) != 2)
                {
                    // 通知服务已接受，独立 SDK 请求与内嵌 QuickPeerPort 共用一个位置，仍须等 ACK。
                    if (notificationRpc && incoming.Phase == 2 && incoming.QuickPort is null &&
                        ReadEncryptedPortRequest(incoming, packet) is { } pending)
                    {
                        ValidateIncomingPort(incoming, pending);
                        incoming.QuickPort = pending;
                    }
                    continue;
                }
                var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
                // 旧握手可以省略目标槽位。认证完成后，明文 Close 必须同时匹配双方槽位。
                if (!decoded.Encrypted && !incoming.MatchesRoute(decoded, allowZeroSlots: incoming.Auth?.Complete != true))
                    continue;
                if (notificationRpc && incoming.Phase == 2 &&
                    (decoded.Local != incoming.Remote || decoded.Remote != incoming.Local))
                    continue;
                var clear = decoded.Encrypted
                    ? incoming.Auth?.Decrypt(decoded.Body.Span)
                        ?? throw new InvalidDataException("未认证的逻辑通道。")
                    : decoded.Body.ToArray();
                body = LogicalInner.Parser.ParseFrom(clear);
                if (incoming.Service == XiaomiLyraProtocol.CastService)
                    MediaTrace.Log.Packet($"CAST incoming <- kind={body.Kind} encrypted={decoded.Encrypted} " +
                        $"upgrade={body.HasUpgrade} status={RejectionStatus(body, decoded.Encrypted)}");
                if (body.Kind is 1 or 2 or 3 && !decoded.Encrypted)
                    throw new InvalidDataException("设备的服务请求未加密。");
                if (decoded.Local != 0) peerSlot = decoded.Local;
            }
            if (body.Kind == 4)
            {
                Exception error = body.Close?.Reason is { } reason && reason != 0
                    ? new XiaomiServiceRejectedException(incoming.Service, reason)
                    : new RemoteCancelledException();
                incoming.Complete(error);
                throw error;
            }
            if (body.Kind == 6 && incoming.Auth?.Complete != true && body.Auth is { } auth)
            {
                if (incoming.Auth is null)
                {
                    if (XiaomiLyraAuth.IsCertificateEnvelope(auth.Payload.Span))
                    {
                        var cached = XiaomiLyraAuth.TryLoadCachedCertificate(
                            _account, _peerType, _peerShort)
                            ?? throw new InvalidDataException(
                                "Xiaomi phone requested cached authentication but no verified certificate is available");
                        incoming.Auth = XiaomiLyraAuth.CreateCertificateServer(
                            _account, _peerType, _peerShort, cached);
                    }
                    else
                    {
                        incoming.Auth = XiaomiLyraAuth.CreateServer(
                            _account, _peerType, _peerShort);
                    }
                }
                var reply = incoming.Auth.HandleServer(auth.Payload.Span);
                incoming.Remote = peerSlot;
                if (reply is { Length: > 0 })
                    await _primary.SendAsync(
                        XiaomiLyraProtocol.EncodeAuthExchange(
                            incoming.Local, incoming.Remote, incoming.Full, reply,
                            auth.HasKind ? auth.Kind : null),
                        cancellationToken);
                if (incoming.Auth.Complete)
                {
                    if (incoming.Auth.PeerFullId != PeerFullId)
                        throw new InvalidDataException("服务请求方与已认证设备不匹配。");
                    var privateData = incoming.Auth.TakePrivateData();
                    if (privateData is { Length: > 0 })
                    {
                        var embedded = LogicalInner.Parser.ParseFrom(privateData);
                        if (embedded.Kind == 1 && embedded.ServiceRequest != null &&
                            !await AcceptIncomingServiceAsync(incoming, embedded, cancellationToken)) return false;
                    }
                }
            }
            else if (body.Kind == 1 && body.ServiceRequest != null &&
                incoming.Auth?.Complete == true)
            {
                incoming.Remote = peerSlot;
                if (!await AcceptIncomingServiceAsync(incoming, body, cancellationToken)) return false;
            }
            else if (body.Kind is 2 or 3 && incoming.Phase == 2)
            {
                if (body.Ack?.StatusCode > 0 || body.ServiceResponse?.Status > 0)
                    throw new IOException("设备拒绝建立通道。");
                // 协议中的控制消息互斥，成功 ACK 可省略 Ack 子消息，仅保留 Kind=3。
                if (notificationRpc && body is not
                    {
                        Kind: 3, HasUpgrade: false, ServiceRequest: null, ServiceResponse: null,
                        Close: null, Sync: null, Auth: null
                    })
                    throw new InvalidDataException("通知通道的服务确认无效。");
                incoming.Remote = peerSlot;
                incoming.Phase = 3;
                return true;
            }
            if (!notificationRpc && incoming.QuickPort != null)
            {
                incoming.Phase = 3;
                return true;
            }
            body = null;
        }
    }

    async Task<bool> AcceptIncomingServiceAsync(
        XiaomiLogical logical, LogicalInner body,
        CancellationToken cancellationToken)
    {
        var request = body.ServiceRequest;
        if (!string.Equals(request.Service, logical.Service, StringComparison.Ordinal))
            throw new InvalidDataException("Xiaomi logical service changed mid-handshake");
        if (logical.Service == XiaomiLyraProtocol.CastService && request.Trust != logical.Trust)
            throw new InvalidDataException("投屏请求的信任等级与协商结果不匹配。");
        if (logical.Service == XiaomiLyraProtocol.CastService)
        {
            MediaTrace.Log.Packet($"CAST <- service medium={request.Medium} upgrade={body.HasUpgrade} trust={request.Trust} flag={request.Flag}");
            if (request.Medium == XiaomiLyraProtocol.MediumP2P)
            {
                if (logical.Phase != 0 || !XiaomiCastUpgrade.IsDirectRequest(body) ||
                    !IsAuthenticatedCast(logical) || !CanOfferLanCast())
                    throw new InvalidDataException("无法在当前局域网上协商手机投屏。");
                var rejection = logical.Auth!.Encrypt(XiaomiCastUpgrade.Reject());
                await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
                    logical.Local, logical.Remote, logical.Full, true, rejection), cancellationToken);
                MediaTrace.Log.Packet("CAST -> service status=52020 fallback=True");
                return false;
            }
        }
        if (logical.Service == XiaomiLyraProtocol.SharedChannelService)
            AuthorizeLocalRingService(logical, request);
        var notificationRpc = XiaomiNotificationRpc.IsService(logical.Service);
        if (notificationRpc)
            AuthorizeNotificationRpc(logical, request, body.HasUpgrade);
        if (!request.UserData.IsEmpty && UserInfo.Parser.ParseFrom(request.UserData).QuickPeerPort is { Length: > 0 } port)
        {
            var quickPort = PeerPortRequest.Parser.ParseFrom(port);
            if (notificationRpc) ValidateIncomingPort(logical, quickPort);
            logical.QuickPort = quickPort;
        }
        var userData = XiaomiLyraProtocol.EncodeUserInfo(
            XiaomiLyraProtocol.WindowsSdkPlatform, "");
        var response = new LogicalInner
        {
            Kind = 2,
            ServiceResponse = new ServiceResponse
            {
                Status = 0,
                UserData = ByteString.CopyFrom(userData),
                Version = 1,
            },
        };
        var encrypted = logical.Auth!.Encrypt(response.ToByteArray());
        await _primary.SendAsync(XiaomiLyraProtocol.EncodeLogicalBody(
            logical.Local, logical.Remote, logical.Full, true, encrypted),
            cancellationToken);
        logical.Phase = 2;
        if (logical.Service == XiaomiLyraProtocol.CastService)
            MediaTrace.Log.Packet($"CAST -> service accepted quickPort={logical.QuickPort != null}");
        return true;
    }

    private static PeerPortRequest? ReadEncryptedPortRequest(XiaomiLogical logical, byte[] packet)
    {
        if (DecodeDataPacket(packet) is not { Kind: 5, Value: { Encrypted: true } frame } ||
            frame.Slot != logical.Local || logical.Auth is not { Complete: true } auth)
            return null;
        var clear = auth.Decrypt(frame.Payload);
        try
        {
            if (clear.Length < 16 || clear[2] != 2) return null;
            if (XiaomiNotificationRpc.IsService(logical.Service) &&
                (clear[0] != 16 || clear[3] != 16 || BinaryPrimitives.ReadUInt16BigEndian(clear.AsSpan(4)) != clear.Length))
                throw new InvalidDataException("通知通道的端口请求头无效。");
            return ParseChannelControl(clear).Body as PeerPortRequest;
        }
        catch (InvalidProtocolBufferException) { return null; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private void ValidateIncomingPort(XiaomiLogical logical, PeerPortRequest request)
    {
        var notificationRpc = XiaomiNotificationRpc.IsService(logical.Service);
        if (request.Key.Length != 32 || (request.HasFull && request.Full != 0 && request.Full != logical.Full) ||
            notificationRpc && request.Id is 0 or > uint.MaxValue)
            throw new InvalidDataException("收到无效的设备媒体通道请求。");

        if (!notificationRpc) return;
        lock (_channelsGate)
        {
            if (_notificationRpc is not { } session || !IsCurrentNotificationRpc(session, logical))
                throw new InvalidDataException("通知通道的设备或授权已失效。");
        }
    }

    async Task<XiaomiMediaServer> AcceptIncomingMediaAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;

        var request = logical.QuickPort;
        logical.QuickPort = null;
        while (request is null)
            request = ReadEncryptedPortRequest(logical, await logical.ReadAsync(cancellationToken));
        ValidateIncomingPort(logical, request);
        cancellationToken.ThrowIfCancellationRequested();
        var notificationRpc = XiaomiNotificationRpc.IsService(logical.Service);
        var media = XiaomiMediaServer.Bind(_localIp, _endpoint.Address, sdkId, request.Key.ToByteArray(), notificationRpc);
        try
        {
            var reply = BuildChannelControl(3, new PeerPortResponse
            {
                RequestId = request.Id,
                SdkId = sdkId,
                Port = (uint)media.Port,
                Version = 1,
            }.ToByteArray());
            await SendSdkDataAsync(logical, logical.Auth!.Encrypt(reply), cancellationToken);
            if (logical.Service == XiaomiLyraProtocol.CastService)
                MediaTrace.Log.Packet("CAST -> PeerPortResponse");
            await media.AcceptAssociationAsync(cancellationToken);
            return media;
        }
        catch
        {
            await media.DisposeAsync();
            throw;
        }
    }

    byte AllocateIncomingLocal()
    {
        for (var local = 128; local <= 255; local++)
            if (!_logicals.Values.Any(item => item.Local == local))
                return (byte)local;
        throw new InvalidOperationException("Too many Xiaomi logical channels");
    }
}
