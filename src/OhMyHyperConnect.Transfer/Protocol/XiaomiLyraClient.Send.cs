// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal async Task SendFilesAsync(
        IReadOnlyList<XiaomiOutgoingFile> files, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        await using var media = await OpenMediaAsync(
            XiaomiLyraProtocol.ShareTransferService, XiaomiLyraProtocol.MishareTrust,
            Encoding.UTF8.GetBytes(XiaomiMiExpress.InitialLink()), cancellationToken);
        await MiExpressTransfer.SendAsync(
            media, _localIp, _endpoint.Address, _deviceName, files, report, cancellationToken);
    }

    async Task<IXiaomiMediaChannel> OpenMediaAsync(
        string service, uint trust, byte[] userData, CancellationToken cancellationToken)
    {
        var logical = await OpenLogicalAsync(service, trust, userData, cancellationToken);
        var portReceived = false;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, logical.Closed);
            setup.CancelAfter(TimeSpan.FromSeconds(35));
            var (sdkId, port, key) = await StartSdkAsync(logical, setup.Token);
            portReceived = true;
            var media = await XiaomiMediaClient.ConnectAsync(
                _localIp, _endpoint.Address, port, sdkId, key, setup.Token);
            MediaTrace.Log.Service(service, "KCP ready");
            return new ServiceChannel(this, logical, media);
        }
        catch (Exception error)
        {
            await TryCloseLogicalAsync(logical);
            cancellationToken.ThrowIfCancellationRequested();
            if (service == XiaomiLyraProtocol.CastService)
            {
                var reason = portReceived
                    ? "手机已分配投屏通道端口，但未完成 KCP 关联，请检查局域网连接。"
                    : "投屏服务已通过认证，但未收到有效的 SDK 端口应答，请重试。";
                throw new ScreenConnectionException(reason, error);
            }
            throw;
        }
    }

    async Task<(uint SdkId, ushort Port, byte[] Key)> StartSdkAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var port = await RequestSdkPortAsync(logical, key, cancellationToken);
            return (port.SdkId, (ushort)port.Port, key);
        }
        catch (Exception error)
        {
            CryptographicOperations.ZeroMemory(key);
            // 对端的 Close 可同时唤醒控制队列和取消令牌，两条路径都保留本次拒绝码。
            if (error is OperationCanceledException or IOException && logical.Rejection is { } rejection)
                throw rejection;
            throw;
        }
    }

    async Task<PeerPortResponse> RequestSdkPortAsync(
        XiaomiLogical logical, byte[] key, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;
        var request = new PeerPortRequest
        {
            Id = sdkId,
            Version = 1,
            Full = logical.Full,
            Key = ByteString.CopyFrom(key),
        };
        var control = BuildChannelControl(2, request.ToByteArray());
        // 部分手机回复服务确认后仍在准备端口。参考 HyperClix 37d8b46 (MIT) 的
        // schedule_sdk_retry，仅重发同一端口请求，业务消息在协商完成后才发送。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        foreach (var seconds in new[] { 4, 8, 8 })
        {
            MediaTrace.Log.Service(logical.Service, "-> SDK PeerPortRequest");
            await SendSdkDataAsync(logical, logical.Auth!.Encrypt(control), timeout.Token);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                return await WaitForPortAsync(logical, sdkId, attempt.Token);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !timeout.IsCancellationRequested)
            {
            }
        }
        throw new TimeoutException("等待设备分配媒体端口超时。");
    }

    private async Task<PeerPortResponse> WaitForPortAsync(
        XiaomiLogical logical, uint sdkId, CancellationToken token)
    {
        while (true)
        {
            var packet = await logical.ReadAsync(token);
            // 最终 ACK 后紧跟的 Close 可能在握手任务切换到端口协商前就已入队。
            if (packet[0] >> 3 == 2)
            {
                HandleLogicalControl(logical, XiaomiLyraProtocol.DecodeLogical(packet));
                continue;
            }
            var decoded = DecodeDataPacket(packet);
            if (decoded is not { Kind: 5, Value: var frame } || frame.Slot != logical.Local ||
                logical.Phase != 3 || logical.Auth is not { Complete: true } auth) continue;

            // HyperOS 在部分服务上返回明文端口应答。共享通道仅接受已通告该能力的
            // 同账号手机或平板。端口只对应本次请求，沿用认证地址与本机生成的媒体密钥。
            MediaTrace.Log.Service(logical.Service, $"<- SDK encrypted={frame.Encrypted} bytes={frame.Payload.Length}");
            if (!frame.Encrypted && !CanUsePlainPortReply(logical)) continue;
            var clear = frame.Encrypted ? auth.Decrypt(frame.Payload) : frame.Payload;
            if (clear.Length < 16 || clear[2] != 3) continue;
            if (!frame.Encrypted && (clear[0] != 16 || clear[3] != 16 ||
                BinaryPrimitives.ReadUInt16BigEndian(clear.AsSpan(4)) != clear.Length)) continue;
            XiaomiChannelControl response;
            try
            {
                response = ParseChannelControl(clear);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
            {
                continue;
            }
            if (response.Body is not PeerPortResponse port ||
                port.RequestId != sdkId || port.SdkId == 0 ||
                port.Port is 0 or > ushort.MaxValue)
                continue;
            MediaTrace.Log.Service(logical.Service, $"<- PeerPortResponse port={port.Port}");
            return port;
        }
    }

    private bool CanUsePlainPortReply(XiaomiLogical logical) => logical.Service switch
    {
        XiaomiLyraProtocol.ShareTransferService or XiaomiLyraProtocol.CastService or
            XiaomiCameraHardware.MetadataService or XiaomiCameraHardware.CommandService => true,
        XiaomiLyraProtocol.SharedChannelService => !_publishReceive &&
            _account.DeviceType == XiaomiLyraProtocol.PcDeviceType && _peerType is 1 or 2 &&
            _powerAvailable && logical.Trust == XiaomiLyraProtocol.SharedChannelTrust &&
            _networking?.Auth?.Complete == true && logical.Auth?.PeerFullId == PeerFullId,
        _ => false
    };

    async Task SendSdkDataAsync(
        XiaomiLogical logical, byte[] encrypted, CancellationToken cancellationToken)
    {
        var wrapper = XiaomiLyraProtocol.EncodeSdkData(logical.Remote, true, encrypted);
        await _primary.SendAsync(wrapper, cancellationToken);
    }

    internal static byte[] BuildChannelControl(byte kind, byte[] body)
    {
        var packet = new byte[16 + body.Length];
        packet[0] = 16;
        packet[2] = kind;
        packet[3] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)packet.Length);
        body.CopyTo(packet, 16);
        return packet;
    }

    internal static XiaomiChannelControl ParseChannelControl(byte[] body)
    {
        if (body.Length < 16)
            throw new InvalidDataException("Truncated Xiaomi SDK control packet");
        return body[2] switch
        {
            2 => new XiaomiChannelControl(2, PeerPortRequest.Parser.ParseFrom(body.AsSpan(16))),
            3 => new XiaomiChannelControl(3, PeerPortResponse.Parser.ParseFrom(body.AsSpan(16))),
            _ => new XiaomiChannelControl(body[2], null),
        };
    }

    static XiaomiDataPacket? DecodeDataPacket(byte[] packet)
    {
        var (kind, body) = XiaomiLyraProtocol.Unmesh(packet);
        if (kind == 4 && body.Length >= 2)
            return new XiaomiDataPacket(4, new XiaomiDataFrame(
                body[0], true, body.AsSpan(1).ToArray()));
        if (kind == 5 && body.Length >= 3 && body[0] != 0 && body[1] is 0 or 1)
            return new XiaomiDataPacket(5, new XiaomiDataFrame(
                body[0], body[1] == 1, body.AsSpan(2).ToArray()));
        return null;
    }
}

internal sealed record XiaomiDataPacket(int Kind, XiaomiDataFrame Value);
internal sealed record XiaomiDataFrame(byte Slot, bool Encrypted, byte[] Payload);
internal sealed record XiaomiChannelControl(byte Kind, object? Body);
