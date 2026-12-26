using System.Net.Sockets;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal async Task MirrorScreenAsync(Action<ReadOnlyMemory<byte>> display, CancellationToken token,
        ChannelReader<ScreenInput>? input = null, Func<bool>? needsKeyFrame = null, ScreenInvitation? invitation = null)
    {
        var opened = false;
        try
        {
            var request = invitation == null ? null : await WaitForScreenApprovalAsync(invitation, token);
            await using var session = await OpenCastSessionAsync(token, request);
            opened = true;
            // 投屏控制仅能指定端口。RTSP、RTP 和 RTCP 都绑定本次认证连接的两端地址。
            await session.RunAsync((port, stop) =>
                WfdReceiver.RunAsync(_localIp, _endpoint.Address, port, display, stop,
                    needsKeyFrame: needsKeyFrame), token, input, request?.SessionId, request is { Source: null });
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException
            or IOException or InvalidDataException or SocketException)
        {
            token.ThrowIfCancellationRequested();
            var reason = (opened, error) switch
            {
                (false, TimeoutException or OperationCanceledException) => "建立投屏通道超时，请检查手机的互联互通设置。",
                (false, _) => "无法打开手机的投屏服务，请检查互联互通设置后重试。",
                (true, TimeoutException) => "等待手机确认投屏超时，请重试并在手机上确认。",
                _ => "手机投屏控制通道已断开，请重试。"
            };
            throw new ScreenConnectionException(reason, error);
        }
    }
}
