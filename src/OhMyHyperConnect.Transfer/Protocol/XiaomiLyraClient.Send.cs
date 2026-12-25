// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal async Task SendFilesAsync(
        IReadOnlyList<XiaomiOutgoingFile> files, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        var logical = await OpenLogicalAsync(
            XiaomiLyraProtocol.ShareTransferService, XiaomiLyraProtocol.MishareTrust,
            Encoding.UTF8.GetBytes(XiaomiMiExpress.InitialLink()), cancellationToken);
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            setup.CancelAfter(TimeSpan.FromSeconds(35));
            var (sdkId, port, key) = await StartSdkAsync(logical, setup.Token);
            var peerIp = _endpoint.Address;
            await using var media = await XiaomiMediaClient.ConnectAsync(
                _localIp, peerIp, port, sdkId, key, setup.Token);
            await MiExpressTransfer.SendAsync(
                media, _localIp, peerIp, _deviceName, files, report, cancellationToken);
        }
        finally
        {
            await TryCloseLogicalAsync(logical);
        }
    }

    async Task<(uint SdkId, ushort Port, byte[] Key)> StartSdkAsync(
        XiaomiLogical logical, CancellationToken cancellationToken)
    {
        var sdkId = BinaryPrimitives.ReadUInt32BigEndian(
            RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffff;
        if (sdkId == 0) sdkId = 1;
        var key = RandomNumberGenerator.GetBytes(32);
        var request = new PeerPortRequest
        {
            Id = sdkId,
            Version = 1,
            Full = logical.Full,
            Key = ByteString.CopyFrom(key),
        };
        var control = BuildChannelControl(2, request.ToByteArray());
        var encrypted = logical.Auth!.Encrypt(control);
        await SendSdkDataAsync(logical, encrypted, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var packet = await ReceiveControlPacketAsync(timeout.Token);
            var decoded = DecodeDataPacket(packet);
            if (decoded is null || decoded.Kind != 5) continue;
            if (decoded.Value.Slot != logical.Local) continue;
            var clear = decoded.Value.Encrypted
                ? logical.Auth.Decrypt(decoded.Value.Payload.AsSpan())
                : decoded.Value.Payload;
            if (clear.Length < 16)
            {
                continue;
            }
            XiaomiChannelControl response;
            try
            {
                response = ParseChannelControl(clear);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException)
            {
                continue;
            }
            if (response.Kind != 3 || response.Body is not PeerPortResponse port ||
                port.RequestId != sdkId || port.SdkId == 0 ||
                port.Port is 0 or > ushort.MaxValue)
                continue;
            return (port.SdkId, (ushort)port.Port, key);
        }
    }

    async Task SendSdkDataAsync(
        XiaomiLogical logical, byte[] encrypted, CancellationToken cancellationToken)
    {
        var wrapper = XiaomiLyraProtocol.EncodeSdkData(
            logical.PeerLocal, true, encrypted);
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
        if (kind == 5 && body.Length >= 3)
            return new XiaomiDataPacket(5, new XiaomiDataFrame(
                body[0], (body[1] & 1) != 0, body.AsSpan(2).ToArray()));
        return null;
    }
}

internal sealed record XiaomiDataPacket(int Kind, XiaomiDataFrame Value);
internal sealed record XiaomiDataFrame(byte Slot, bool Encrypted, byte[] Payload);
internal sealed record XiaomiChannelControl(byte Kind, object? Body);
