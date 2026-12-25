// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal async Task<IReadOnlyList<string>> ReceiveFilesAsync(
        string destination, Func<IReadOnlyList<TransferFile>, Task<bool>> confirm,
        Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        var logical = await WaitForIncomingLogicalAsync(cancellationToken);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        setup.CancelAfter(TimeSpan.FromSeconds(30));
        await using var media = await AcceptIncomingMediaAsync(logical, setup.Token);
        return await MiExpressTransfer.ReceiveAsync(
            media, _localIp, _endpoint.Address, destination,
            confirm, report, cancellationToken);
    }

    async Task<XiaomiLogical> WaitForIncomingLogicalAsync(
        CancellationToken cancellationToken)
    {
        XiaomiLogical? incoming = null;
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(exchange.Token);
            var (kind, _) = XiaomiLyraProtocol.Unmesh(packet);
            if (kind != 2) continue;

            var decoded = XiaomiLyraProtocol.DecodeLogical(packet);
            if (incoming is not null && decoded.Full != incoming.Full) continue;
            var clear = decoded.Encrypted
                ? incoming?.Auth?.Decrypt(decoded.Body.Span)
                    ?? throw new InvalidDataException(
                        "Xiaomi sent encrypted data before inbound authentication")
                : decoded.Body.ToArray();
            var body = LogicalInner.Parser.ParseFrom(clear);

            if (incoming is null)
            {
                if (body.Kind != 5 || body.Sync is not { } sync ||
                    sync.Service is not (
                        XiaomiLyraProtocol.PcShareTransferService or
                        XiaomiLyraProtocol.ShareTransferService))
                    continue;
                exchange.CancelAfter(TimeSpan.FromSeconds(45));
                var local = AllocateIncomingLocal();
                incoming = new XiaomiLogical(
                    local, decoded.Full, sync.Service, sync.Trust, [])
                {
                    Remote = decoded.Local,
                    PeerLocal = decoded.Local,
                };
                _logicals[decoded.Full] = incoming;
                await _primary.SendAsync(
                    XiaomiLyraProtocol.EncodeServiceSyncReply(
                        local, decoded.Local, decoded.Full, sync.Service, _account.Uid),
                    cancellationToken);
                continue;
            }

            if (body.Kind == 4) throw new RemoteCancelledException();
            incoming.Remote = decoded.Local;
            incoming.PeerLocal = decoded.Local;
            if (body.Kind == 6 && body.Auth is { } auth)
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
                if (reply is { Length: > 0 })
                    await _primary.SendAsync(
                        XiaomiLyraProtocol.EncodeAuthExchange(
                            incoming.Local, incoming.Remote, incoming.Full, reply),
                        cancellationToken);
                if (incoming.Auth.Complete)
                {
                    if (incoming.Auth.PeerFullId != PeerFullId)
                        throw new InvalidDataException("文件发送方与已认证设备不匹配。");
                    var privateData = incoming.Auth.TakePrivateData();
                    if (privateData is { Length: > 0 })
                    {
                        var embedded = LogicalInner.Parser.ParseFrom(privateData);
                        if (embedded.Kind == 1 && embedded.ServiceRequest is { } request)
                            await AcceptIncomingServiceAsync(
                                incoming, request, cancellationToken);
                    }
                }
                continue;
            }
            if (body.Kind == 1 && body.ServiceRequest is { } serviceRequest &&
                incoming.Auth?.Complete == true)
            {
                await AcceptIncomingServiceAsync(
                    incoming, serviceRequest, cancellationToken);
                continue;
            }
            if (body.Kind is 2 or 3 && incoming.Phase >= 2)
                return incoming;
        }
    }

    async Task AcceptIncomingServiceAsync(
        XiaomiLogical logical, ServiceRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Service, logical.Service, StringComparison.Ordinal))
            throw new InvalidDataException("Xiaomi logical service changed mid-handshake");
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
    }

    async Task<XiaomiMediaServer> AcceptIncomingMediaAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;

        while (true)
        {
            var packet = await ReceiveControlPacketAsync(cancellationToken);
            var decoded = DecodeDataPacket(packet);
            if (decoded is null || decoded.Kind != 5 ||
                decoded.Value.Slot != logical.Local)
                continue;
            var clear = decoded.Value.Encrypted
                ? logical.Auth!.Decrypt(decoded.Value.Payload.AsSpan())
                : decoded.Value.Payload;
            if (clear.Length < 16) continue;
            XiaomiChannelControl control;
            try { control = ParseChannelControl(clear); }
            catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
            {
                continue;
            }
            if (control.Kind != 2 || control.Body is not PeerPortRequest request ||
                request.Key.Length != 32)
                continue;

            var media = XiaomiMediaServer.Bind(
                _localIp, _endpoint.Address, sdkId,
                request.Key.ToByteArray());
            try
            {
                var reply = BuildChannelControl(3, new PeerPortResponse
                {
                    RequestId = request.Id,
                    SdkId = sdkId,
                    Port = (uint)media.Port,
                    Version = 1,
                }.ToByteArray());
                var encrypted = logical.Auth!.Encrypt(reply);
                await SendSdkDataAsync(logical, encrypted, cancellationToken);
                await media.AcceptAssociationAsync(cancellationToken);
                return media;
            }
            catch
            {
                await media.DisposeAsync();
                throw;
            }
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
