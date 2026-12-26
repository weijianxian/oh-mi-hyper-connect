using Google.Protobuf;
using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiCastUpgrade
{
    private const ulong WifiDirect = 32;

    internal static bool IsDirectRequest(LogicalInner body)
    {
        if (body is not
            {
                Kind: 1,
                ServiceRequest:
                {
                    Service: XiaomiLyraProtocol.CastService,
                    Trust: XiaomiLyraProtocol.PairTrust or XiaomiLyraProtocol.CastTrust,
                    Medium: WifiDirect,
                    Flag: 1
                }
            })
            return false;

        // LogicalInner 用独立可选字段表示指令。按允许的信封比较，排除混入的指令及未知字段。
        var request = new LogicalInner { Kind = 1, ServiceRequest = body.ServiceRequest };
        if (body.HasUpgrade)
        {
            if (!IsServerQuery(body.Upgrade)) return false;
            request.Upgrade = body.Upgrade;
        }
        return body.Equals(request);
    }

    private static bool IsServerQuery(ByteString data)
    {
        LogiConnUpgradeFrame frame;
        try { frame = LogiConnUpgradeFrame.Parser.ParseFrom(data); }
        catch (InvalidProtocolBufferException) { return false; }

        if (frame.ServerQuery is not { } query || frame.CalculateSize() != data.Length ||
            query.Config is { HasMedium: true, Medium: not WifiDirect } ||
            query.Roles is { HasMedium: true, Medium: not WifiDirect } ||
            query.CanBeClient > 1 || query.CanBeServer > 1)
            return false;

        // 保留手机在 Config 和 Roles 中附带的频率、角色扩展，只允许一种升级指令。
        return frame.Equals(new LogiConnUpgradeFrame
        {
            UpgradeType = 2,
            ServerQuery = new ServerQuery
            {
                Config = query.Config,
                CanBeClient = query.CanBeClient,
                CanBeServer = query.CanBeServer,
                Flag4 = query.Flag4,
                Roles = query.Roles
            }
        });
    }

    internal static byte[] Reject() => new LogicalInner
    {
        Kind = 2,
        ServiceResponse = new ServiceResponse { Status = 52020 }
    }.ToByteArray();
}
