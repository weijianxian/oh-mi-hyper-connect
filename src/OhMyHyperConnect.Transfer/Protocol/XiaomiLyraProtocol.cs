// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Security.Cryptography;
using System.Text;
using System.IO;
using Google.Protobuf;
using Hyperclix.Proto.Features;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>
/// Wire codecs recovered from Xiaomi HyperConnect / Lyra and cross-checked
/// against HyperClix (MIT). This layer is independent of MiPcContinuity.
/// </summary>
internal static class XiaomiLyraProtocol
{
    internal const int CompleteRequestTag = 7;
    internal const int CompleteResponseTag = 8;
    internal const string NetworkingService = "00150323";
    internal const string ShareTransferService = "com.miui.mishare.connectivity:miLyraShareTransfer";
    internal const string PcShareTransferService = "pcmanager:miLyraShareTransfer";
    internal const string PhoneClipboardService = "com.milink.service:universalClipboard";
    internal const string PcClipboardService = "pcmanager:universalClipboard";
    internal const string CastService = "com.xiaomi.mirror:cast";
    internal const uint CastTrust = 0x30;
    internal const string RecentAppsService = "com.xiaomi.mirror:RecentApps";
    internal const string SharedChannelService = "com.milink.service:shared_channel";
    internal const uint SharedChannelTrust = 0x30;
    internal const uint MishareTrust = 48;
    internal const uint SharedTrust = 0x28;
    internal const uint SameGroupTrust = 0x30;
    internal const uint PcDeviceType = 4;
    internal const uint OtherPcDeviceType = 21;
    internal const uint WindowsSdkPlatform = 2;
    internal const uint PairTrust = 16;
    internal const ulong MediumP2P = 32;
    internal const ulong MediumLan = 128;
    internal const ulong MediumLan1 = 0x100;

    internal static byte[] Mesh(byte kind, ReadOnlySpan<byte> payload)
    {
        int length = payload.Length + 4;
        if (kind > 31 || length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(payload));
        var frame = new byte[length];
        frame[0] = (byte)(kind << 3 | 1);
        frame[1] = 4;
        frame[2] = (byte)(length >> 8);
        frame[3] = (byte)length;
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    internal static (byte Kind, byte[] Payload) Unmesh(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4) throw new InvalidDataException("truncated Lyra mesh header");
        int length = frame[2] << 8 | frame[3];
        int headerLength = frame[1] & 15;
        if (length != frame.Length || headerLength < 4 || headerLength > length)
            throw new InvalidDataException("invalid Lyra mesh framing");
        return ((byte)(frame[0] >> 3), frame[headerLength..].ToArray());
    }

    internal static byte[] EncodePhysicalSync(
        string name, string shortId, string accountId, uint deviceType,
        ulong medium, long timestampMs, bool hasWireless = false)
    {
        var device = new PhysicalDevice
        {
            ShortId = ByteString.CopyFrom(Encoding.UTF8.GetBytes(shortId)),
            Version = 1,
            AccountId = ByteString.CopyFrom(Encoding.UTF8.GetBytes(accountId)[..4]),
            DeviceType = deviceType,
            Name = name,
            SupportedMedium = MediumLan | medium,
        };
        if (deviceType == PcDeviceType && hasWireless)
        {
            // mi-hyperconnect-lite proximity.rs 的 PC Wi-Fi 能力。缺少字段 10 时部分手机在认证后返回 36018。
            device.WifiProto = new WifiCapabilities { Flags = 0x0060_1840 }.ToByteString();
            device.SupportedMedium |= MediumP2P;
        }
        var outer = new PhysicalOuter
        {
            Envelope = new PhysicalEnvelope
            {
                Frame = new PhysicalFrameInner
                {
                    Id = 1,
                    Kind = 1,
                    SyncRequest = new PhysicalSync
                    {
                        Timestamp = (ulong)timestampMs,
                        Device = device,
                        Medium = medium,
                        MediumDup = medium,
                    },
                },
            },
        };
        return Mesh(1, outer.ToByteArray());
    }

    internal static PhysicalDecoded DecodePhysical(ReadOnlySpan<byte> packet)
    {
        var (kind, payload) = Unmesh(packet);
        if (kind != 1) throw new InvalidDataException($"unexpected Lyra physical mesh kind {kind}");
        var outer = PhysicalOuter.Parser.ParseFrom(payload);
        var frame = outer.Envelope?.Frame
            ?? throw new InvalidDataException("Lyra physical frame is missing");
        return new PhysicalDecoded(
            frame.Id, frame.Kind, frame.SyncRequest, frame.SyncReply,
            frame.Heartbeat, frame.HeartbeatAck, frame.Close, frame.CloseAck);
    }

    internal static byte[] EncodeLogical(
        byte local, byte remote, uint full, bool encrypted, LogicalInner body)
    {
        return EncodeLogicalBody(local, remote, full, encrypted, body.ToByteArray());
    }

    internal static byte[] EncodeLogicalBody(
        byte local, byte remote, uint full, bool encrypted, ReadOnlySpan<byte> body)
    {
        var outer = new LogicalOuter
        {
            Envelope = new LogicalEnvelopeMsg
            {
                Frame = new LogicalFrameMsg
                {
                    Local = local,
                    Remote = remote,
                    Full = full,
                    Encrypted = encrypted,
                    Body = ByteString.CopyFrom(body.ToArray()),
                },
            },
        };
        return Mesh(2, outer.ToByteArray());
    }

    internal static LogicalDecoded DecodeLogical(ReadOnlySpan<byte> packet) =>
        TryDecodeLogical(packet) ?? throw new InvalidDataException("逻辑通道槽位超出范围。");

    internal static LogicalDecoded? TryDecodeLogical(ReadOnlySpan<byte> packet)
    {
        var (kind, payload) = Unmesh(packet);
        if (kind != 2) throw new InvalidDataException($"unexpected Lyra logical mesh kind {kind}");
        var outer = LogicalOuter.Parser.ParseFrom(payload);
        var frame = outer.Envelope?.Frame
            ?? throw new InvalidDataException("Lyra logical frame is missing");
        if (frame.Local > byte.MaxValue || frame.Remote > byte.MaxValue) return null;
        return new LogicalDecoded(
            (byte)frame.Local, (byte)frame.Remote, frame.Full, frame.Encrypted,
            frame.Body.Memory);
    }

    internal static byte[] BuildUidFeature(string uid)
    {
        var nonce = RandomNumberGenerator.GetBytes(8);
        var uidHash = SHA256.HashData(Encoding.UTF8.GetBytes(uid));
        var digest = SHA256.HashData(nonce.Concat(uidHash).ToArray());
        return new UidFeature
        {
            Nonce = ByteString.CopyFrom(nonce),
            Digest = ByteString.CopyFrom(digest),
        }.ToByteArray();
    }

    internal static byte[] EncodeServiceSync(
        byte local, uint full, string service, uint trust, uint timeoutMs, string uid)
    {
        var inner = new LogicalInner
        {
            Kind = 5,
            Sync = new LogicalSync
            {
                TimeoutMs = timeoutMs,
                Trust = trust,
                Service = service,
                UidFeature = ByteString.CopyFrom(BuildUidFeature(uid)),
            },
        };
        return EncodeLogical(local, 0, full, encrypted: false, inner);
    }

    internal static byte[] EncodeServiceSyncReply(
        byte local, byte remote, uint full, string service, string uid, uint trust = PairTrust)
    {
        var inner = new LogicalInner
        {
            Kind = 5,
            Sync = new LogicalSync
            {
                TimeoutMs = 10_000,
                Trust = service == SharedChannelService ? SharedChannelTrust : trust,
                Service = service,
                UidFeature = ByteString.CopyFrom(BuildUidFeature(uid)),
            },
        };
        return EncodeLogical(local, remote, full, encrypted: false, inner);
    }

    internal static byte[] EncodeAuthExchange(
        byte local, byte remote, uint full, byte[] payload, ulong? exchangeId)
    {
        // AuthExchange.kind 标识本轮交换。首次请求按连接分配，响应回显对端字段。
        var exchange = new AuthExchange { Payload = ByteString.CopyFrom(payload) };
        if (exchangeId.HasValue) exchange.Kind = exchangeId.Value;
        return EncodeLogical(local, remote, full, false, new LogicalInner
        {
            Kind = 6,
            Auth = exchange,
        });
    }

    internal static byte[] EncodeUserInfo(uint platform, string userData)
    {
        // 与 HyperClix 37d8b46 (MIT) messages/lyra/logical.rs 一致，空载荷省略 proto2 可选字段。
        var info = new UserInfo
        {
            Platform = platform,
            PackageName = ByteString.CopyFromUtf8("org.xconnect.lab"),
            Version = 1,
        };
        if (userData.Length != 0) info.UserData = ByteString.CopyFromUtf8(userData);
        return info.ToByteArray();
    }

    internal static byte[] EncodeServiceRequestUserData(
        string service, ReadOnlySpan<byte> userData)
    {
        if (service == NetworkingService) return [];
        return EncodeUserInfo(
            WindowsSdkPlatform, Encoding.UTF8.GetString(userData));
    }

    internal static byte[] EncodeNetworkingData(
        byte slot, bool encrypted, ReadOnlySpan<byte> payload)
    {
        _ = encrypted;
        var body = new byte[payload.Length + 1];
        body[0] = slot;
        payload.CopyTo(body.AsSpan(1));
        return Mesh(4, body);
    }

    internal static byte[] EncodeSdkData(
        byte slot, bool encrypted, ReadOnlySpan<byte> payload)
    {
        var body = new byte[payload.Length + 2];
        body[0] = slot;
        body[1] = encrypted ? (byte)1 : (byte)0;
        payload.CopyTo(body.AsSpan(2));
        return Mesh(5, body);
    }

    internal static byte[] EncodeNetworkingSync(uint version, NetworkDevice device)
    {
        return new NetworkingEnvelope
        {
            Kind = 1,
            Sync = new NetworkingSyncBody { Version = version, Device = device },
        }.ToByteArray();
    }

    internal static byte[] EncodeNetworkingReply(
        ulong status, uint version, NetworkDevice device)
    {
        return new NetworkingEnvelope
        {
            Kind = 2,
            Reply = new NetworkingReplyBody
            {
                Status = status,
                Version = version,
                Device = device,
            },
        }.ToByteArray();
    }

    internal static NetworkDevice BuildNetworkDevice(
        XiaomiLyraAccount account, string name, string localIp, int kcpPort,
        bool publishReceive = false, bool hasWireless = false)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var signature = account.Key.SignData(
            nonce, HashAlgorithmName.SHA256,
            System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        var device = new NetworkDevice
        {
            Name = name,
            DeviceType = (ulong)account.DeviceType,
            FullId = ByteString.CopyFrom(Encoding.ASCII.GetBytes(account.FullId)),
            AccountId = ByteString.CopyFrom(Encoding.ASCII.GetBytes(account.AccountId)),
            SupportedMedium = MediumLan | MediumLan1 |
                (hasWireless && !publishReceive && account.DeviceType == PcDeviceType ? MediumP2P : 0),
            MarketName = name,
            ShortId = account.ShortId,
            LanIp = ByteString.CopyFrom(Encoding.ASCII.GetBytes(localIp)),
            LanPort = (uint)kcpPort,
            Group = new DeviceGroupOuter
            {
                Version = 1,
                Group = new DeviceGroupInner
                {
                    Kind = 3,
                    Credential = new DeviceCredential
                    {
                        Nonce = ByteString.CopyFrom(nonce),
                        Certificate = ByteString.CopyFrom(account.Cert3.RawData),
                        Signature = ByteString.CopyFrom(signature),
                    },
                },
            },
            // shared_channel 的手机侧确认会比对本机 build_region；未配置时先使用大陆区域，
            // 并在 Networking 中采用已认证手机通告的真实区域。
            Region = "cn",
        };
        if (publishReceive)
        {
            device.Services.Add(DeviceService(
                "com.miui.mishare.connectivity", "miLyraShare"));
        }
        else
        {
            // HyperClix 37d8b46 (MIT) session/device.rs：手机只向声明此服务的电脑回报剪贴板能力。
            device.ServiceVersion = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // CAST 能力版本 1，支持 WLAN 和手机端的投屏授权提示。
            device.Services.Add(DeviceService("com.xiaomi.mirror", "cast", [1, 0, 0x40, 0x10]));
            if (account.DeviceType == PcDeviceType)
            {
                device.Services.Add(DeviceService("com.xiaomi.mirror", "RecentApps", [1]));
                device.Services.Add(DeviceService("com.milink.service", "shared_channel", [1]));
            }
            device.Services.Add(DeviceService("pcmanager", "universalClipboard", [1]));
            // 元数据版本和接力入口常驻，相机的三项服务随预览一同发布和撤销。
            device.Services.Add(DeviceService("com.milink.service", "publicMetadataVersion", [0, 0]));
            device.Services.Add(DeviceService("com.milink.service", "miHandoff"));
        }
        return device;
    }

    internal static NetworkDevice WithNotifications(NetworkDevice current, bool enable)
    {
        if (current.DeviceType != PcDeviceType) throw new InvalidOperationException("通知需要 PC 主连接。");
        var device = current.Clone();
        for (int index = device.Services.Count - 1; index >= 0; index--)
        {
            var service = device.Services[index];
            if ((service.App, service.Name) is ("com.milink.service", "NotificationTrans" or "notifi_trans")
                or ("pcmanager", "NotificationTrans") or (XiaomiAssistantProtocol.Package, XiaomiMessageCenter.Assistant))
                device.Services.RemoveAt(index);
        }
        if (enable)
        {
            byte[] data = [0x35, 1, 1, 3];
            device.Services.Add(DeviceService("com.milink.service", "NotificationTrans", data));
            device.Services.Add(DeviceService("com.milink.service", XiaomiMessageCenter.Notifications, data));
            device.Services.Add(DeviceService("pcmanager", "NotificationTrans", data));
            var localId = XiaomiAssistantProtocol.LocalId(current.FullId.ToStringUtf8());
            device.Services.Add(DeviceService(XiaomiAssistantProtocol.Package, XiaomiMessageCenter.Assistant,
                XiaomiAssistantProtocol.ServiceData(localId)));
        }
        device.ServiceVersion = Math.Max(current.ServiceVersion + 1, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return device;
    }

    static DeviceService DeviceService(string app, string name, byte[]? data = null)
    {
        var service = new DeviceService
        {
            App = app,
            Name = name,
            Status = 1,
        };
        if (data is { Length: > 0 })
            service.Data = ByteString.CopyFrom(data);
        return service;
    }

    internal static byte[] EncodeFileRequest(
        int requestId, string deviceName, string jobId, IEnumerable<XiaomiWireFile> files)
    {
        var body = new FileSendRequestBody
        {
            RequestId = requestId,
            DeviceName = deviceName,
            JobId = jobId,
        };
        body.Files.AddRange(files.Select(file => new WireFileInfo
        {
            Name = file.Name,
            Size = file.Size,
            Id = file.Id,
            Hash = file.Hash,
            MimeType = file.MimeType,
        }));
        return new FileSendEnvelope
        {
            Tag = 1,
            Version = 1,
            Body = ByteString.CopyFrom(body.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeFileRequestResponse(int requestId, bool accept)
    {
        var body = new FileSendRequestResponseBody
        {
            RequestId = requestId,
            RejectReason = accept ? 0UL : 1UL,
        };
        return new FileSendEnvelope
        {
            Tag = 2,
            Version = 1,
            Body = ByteString.CopyFrom(body.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeCompleteResponse(int requestId)
    {
        return new FileSendEnvelope
        {
            Tag = CompleteResponseTag,
            Version = 1,
            Body = ByteString.CopyFrom(new FileSendCompleteResponseBody
            {
                RequestId = requestId,
                Action = "wifi",
            }.ToByteArray()),
        }.ToByteArray();
    }

    internal static byte[] EncodeCompleteRequest() =>
        new FileSendEnvelope { Tag = CompleteRequestTag }.ToByteArray();

    internal static byte[] EncodeCancelRequest(int requestId) =>
        new FileSendEnvelope
        {
            Tag = 3,
            Version = 1,
            Body = new FileSendCancelBody { RequestId = requestId, Reason = 0 }.ToByteString(),
        }.ToByteArray();
}

internal sealed record PhysicalDecoded(
    ulong Id, ulong Kind, PhysicalSync? SyncRequest, PhysicalSyncReply? SyncReply,
    PhysicalHeartbeat? Heartbeat, PhysicalHeartbeatAck? HeartbeatAck,
    PhysicalClose? Close, PhysicalCloseAck? CloseAck);

internal sealed record LogicalDecoded(
    byte Local, byte Remote, uint Full, bool Encrypted, ReadOnlyMemory<byte> Body);

internal sealed record XiaomiWireFile(
    string Name, ulong Size, string Id, string Hash, string MimeType);
