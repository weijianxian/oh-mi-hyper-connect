using System.Security.Cryptography;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiCastProtocol
{
    internal static byte[] RelayReceived(ulong sessionId) =>
        Frame(18, new RelayReceipt { SessionId = sessionId, EventId = 15, Result = 1 });

    // 和通知一样，在帧首字节到达时确定接收方。读完半帧时不能改投下一次查询。
    private XiaomiRelayQuery? CaptureRelay(byte type) =>
        type is XiaomiRelayQuery.Foreground or XiaomiRelayQuery.AppIntent or XiaomiRelayQuery.Browser
            ? XiaomiLyraClient.GetRelayQuery(channel) : null;

    private async Task ReadRelayAsync(XiaomiRelayQuery query, byte type, int length, CancellationToken token)
    {
        if (query.Finished || length is <= 0 or > XiaomiRelayQuery.MaxPayload)
        {
            await ReadExactlyAsync(length, null, token);
            return;
        }
        var data = new byte[length];
        try
        {
            await ReadExactlyAsync(length, data, token);
            query.Receive(type, data, channel);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
