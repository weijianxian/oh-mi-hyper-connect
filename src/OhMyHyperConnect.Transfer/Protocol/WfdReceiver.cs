// 参考 HyperClix 37d8b46 (MIT) crates/hyperclix-media/src/wfd/mod.rs 和 wfd_bridge.rs。
// Copyright (c) 2026 linglitel，许可见 LICENSE.hyperclix.txt。改用 Windows 套接字和同步 TS 回调。
using System.Net;
using System.Net.Sockets;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class WfdReceiver
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FirstPacketTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MediaTimeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] RtpProbe = [0x80, 33, 0, 0, 0, 0, 0, 0, 0x58, 0x43, 0x4c, 0x42];
    private static readonly byte[] ReceiverReport = [0x80, 201, 0, 1, 0x58, 0x43, 0x4c, 0x42];

    /// <summary>同步交付完整 MPEG-TS 包。回调返回后接收缓冲区会复用，异步使用前须复制。</summary>
    internal static async Task RunAsync(IPAddress localIp, IPAddress peerIp, int port,
        Action<ReadOnlyMemory<byte>> onTransportStream, CancellationToken cancellationToken,
        string? cameraVideoFormats = null, Func<bool>? needsKeyFrame = null)
    {
        ArgumentNullException.ThrowIfNull(onTransportStream);
        cancellationToken.ThrowIfCancellationRequested();
        var peer = new IPEndPoint(peerIp, port);
        using var client = new TcpClient(new IPEndPoint(localIp, 0)) { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        WfdSession? session = null;
        try
        {
            XiaomiLyraDiscovery.VerifyRoute(localIp, peerIp);
            MediaTrace.Log.Packet($"WFD connect port={port} camera={cameraVideoFormats != null}");
            deadline.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(peer, deadline.Token).ConfigureAwait(false);
            deadline.CancelAfter(HandshakeTimeout);

            var local = (IPEndPoint)client.Client.LocalEndPoint!;
            // 接收侧使用协议族通配地址。发现时选中的本机地址不一定等于手机实际路由
            // 选中的出口地址，绑定到单一网卡会收不到 SETUP 之后发往另一地址的首个媒体包。
            var sockets = BindPair(local.Address);
            using var rtp = sockets.Rtp;
            using var rtcp = sockets.Rtcp;
            var rtsp = new WfdRtsp(client.GetStream());
            session = new WfdSession(rtsp, peer, ((IPEndPoint)rtp.LocalEndPoint!).Port,
                (media, token) => ProbeAsync(rtp, rtcp, media, token), cameraVideoFormats);

            try
            {
                await ReceiveAsync(rtsp, session, rtp, rtcp, onTransportStream, deadline, needsKeyFrame)
                    .ConfigureAwait(false);
            }
            finally
            {
                await session.TryTeardownAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reason = session switch
            {
                null => "连接手机投屏端口超时。",
                { AwaitingSetup: true } => "等待手机确认投屏端口超时（RTSP SETUP）。",
                { AwaitingPlay: true } => "等待手机开始推流超时（RTSP PLAY）。",
                { Playing: false, Media.ReceivedMedia: true } => "投屏暂停后等待手机保活超时。",
                { Playing: false } => "手机投屏 RTSP 协商超时。",
                { Media: { ReceivedMedia: false } media } => FirstPacketFailure(media),
                _ => "手机投屏数据接收超时。"
            };
            throw new ScreenConnectionException(reason, error);
        }
        catch (Exception error) when (error is SocketException or IOException or InvalidDataException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reason = session switch
            {
                null => "无法建立投屏网络连接，请检查两端的局域网连接。",
                { Media.ReceivedMedia: true } => "手机画面传输中断，请重新投屏。",
                { Playing: true, Media: { } media } when error is EndOfStreamException => FirstPacketFailure(media),
                { Playing: true } => "已连接手机，接收投屏数据失败，请检查网络。",
                _ => "与手机协商投屏格式失败，请重新投屏。"
            };
            throw new ScreenConnectionException(reason, error);
        }
    }

    internal static string FirstPacketFailure(WfdRtp media) => media switch
    {
        { ReceivedFromPeer: false } => "手机已确认推流，但未收到视频数据。请检查手机 VPN 是否允许局域网直连，以及电脑防火墙是否允许本应用接收 UDP。",
        { ReceivedOnExpectedPort: false } => "手机的 UDP 源端口与协商结果不符，无法确认视频流。请在手机 VPN 中设置局域网直连后重试。",
        _ => "已收到手机数据，但无法识别 RTP 视频包，请重新投屏。"
    };

    internal static (Socket Rtp, Socket Rtcp) BindPair(IPAddress localAddress)
    {
        var address = localAddress.AddressFamily == AddressFamily.InterNetworkV6
            ? IPAddress.IPv6Any : IPAddress.Any;
        for (var attempt = 1; ; attempt++)
        {
            var first = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            Socket? second = null;
            try
            {
                // 通配地址必须独占端口，避免具体网卡上已绑定的 CAST 通道截走媒体包。
                first.ExclusiveAddressUse = true;
                first.Bind(new IPEndPoint(address, 0));
                var port = ((IPEndPoint)first.LocalEndPoint!).Port;
                // 复用系统分配的首个端口，RTP 用偶数，RTCP 紧随其后。
                var even = port % 2 == 0;
                second = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                second.ExclusiveAddressUse = true;
                second.Bind(new IPEndPoint(address, even ? port + 1 : port - 1));
                var (rtp, rtcp) = even ? (first, second) : (second, first);
                rtp.ReceiveBufferSize = 2 * 1024 * 1024;
                return (rtp, rtcp);
            }
            catch (Exception error)
            {
                first.Dispose();
                second?.Dispose();
                if (attempt >= 16 || error is not SocketException
                    { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
                    throw;
            }
        }
    }

    private static bool IsPeerUnreachable(SocketException error) =>
        error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused
            or SocketError.HostUnreachable;

    // 用接收套接字向 SETUP 明确返回的端口发送探测，让 Windows 建立双向 UDP 流。
    // 部分 Android WFD 实现把零字节数据报视为断开，RTP 探测保留完整包头。
    private static async ValueTask ProbeAsync(Socket rtp, Socket rtcp, WfdRtp media, CancellationToken token)
    {
        if (media.RtpEndpoint is { } rtpTarget)
            await TrySendUdpAsync(rtp, RtpProbe, rtpTarget, token).ConfigureAwait(false);
        if (media.RtcpEndpoint is { } rtcpTarget)
            await TrySendUdpAsync(rtcp, ReceiverReport, rtcpTarget, token).ConfigureAwait(false);
    }

    private static async ValueTask TrySendUdpAsync(Socket socket, ReadOnlyMemory<byte> packet,
        IPEndPoint target, CancellationToken token)
    {
        try
        {
            await socket.SendToAsync(packet, target, token).ConfigureAwait(false);
        }
        catch (SocketException error) when (IsPeerUnreachable(error) ||
            error.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable)
        {
            // 手机端口尚未就绪或出站受限时，仍可被动接收。
        }
    }

    private static async Task ReceiveAsync(WfdRtsp rtsp, WfdSession session, Socket rtp, Socket rtcp,
        Action<ReadOnlyMemory<byte>> onTransportStream, CancellationTokenSource deadline,
        Func<bool>? needsKeyFrame)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = pending.Token;
        var rtpBuffer = new byte[65536];
        var rtcpBuffer = new byte[65536];
        var endpoint = new IPEndPoint(
            rtp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var started = false;
        long received = 0, accepted = 0, bytes = 0;
        long nextReport = 0;
        Task? retry = null;
        Task? deferredRecovery = null;

        ValueTask RecoverAsync(bool rtpLoss)
        {
            if (!rtpLoss && needsKeyFrame?.Invoke() != true)
            {
                deferredRecovery = null;
                return ValueTask.CompletedTask;
            }
            // RTP 跳号已在 TryRead 限频。解码端的需求合并到一次到期复核，即使没有下一包也能补发。
            if (!rtpLoss && !session.Media!.TryRequestFeedback(Environment.TickCount64, out var delay))
            {
                deferredRecovery ??= Task.Delay(delay, token);
                return ValueTask.CompletedTask;
            }
            deferredRecovery = null;
            MediaTrace.Log.Packet(rtpLoss ? "WFD IDR reason=RTP" : "WFD IDR reason=decoder");
            return session.RequestIdrAsync(token);
        }

        async Task<SocketReceiveFromResult> ReadUdpAsync(Socket socket, Memory<byte> buffer)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return await socket.ReceiveFromAsync(buffer, endpoint, token).ConfigureAwait(false);
                }
                catch (SocketException error) when (IsPeerUnreachable(error))
                {
                    // Windows 会在下一次接收时报告先前 UDP 发送引起的 ICMP 端口不可达。
                }
            }
        }

        // 三路各保留一次待读。串行处理事件，RTSP 回应与丢包恢复共用同一条写入路径。
        var control = rtsp.ReadAsync(token);
        var media = ReadUdpAsync(rtp, rtpBuffer);
        var reports = ReadUdpAsync(rtcp, rtcpBuffer);
        try
        {
            while (true)
            {
                // SETUP 发出后保留抢先到达的 UDP 包，等响应确定服务端口后再校验。
                // 等待 PLAY 时已可应答 RTCP，首批 RTP 仍留在待读和套接字队列中。
                var ready = session switch
                {
                    { AwaitingSetup: true } => control,
                    { AwaitingPlay: true } => await Task.WhenAny(control, reports).ConfigureAwait(false),
                    _ when retry != null => await Task.WhenAny(control, reports, media, retry).ConfigureAwait(false),
                    _ when deferredRecovery != null =>
                        await Task.WhenAny(control, reports, deferredRecovery, media).ConfigureAwait(false),
                    _ => await Task.WhenAny(control, reports, media).ConfigureAwait(false),
                };
                token.ThrowIfCancellationRequested();
                if (ready == control)
                {
                    var message = await control.ConfigureAwait(false);
                    if (message is null)
                    {
                        if (!started) throw new EndOfStreamException("投屏设备在协商期间断开连接。");
                        if (session.Playing && session.Media is { ReceivedMedia: false })
                            throw new EndOfStreamException("手机在首个视频包到达前断开连接。");
                        return;
                    }
                    var wasPlaying = session.Playing;
                    if (!await session.HandleAsync(message, token).ConfigureAwait(false)) return;
                    started |= session.Playing;
                    if (!session.Playing) deferredRecovery = null;
                    if (session.Playing && !wasPlaying) session.Media!.DeferFeedback(Environment.TickCount64);
                    // 播放期间只让有效 TS 续期，暂停期间改由 RTSP 保活续期。
                    if (session.Playing && !wasPlaying && session.Media is { ReceivedMedia: false })
                    {
                        deadline.CancelAfter(FirstPacketTimeout);
                        retry = Task.Delay(ProbeRetryDelay, token);
                    }
                    else if (started && (!session.Playing || !wasPlaying))
                    {
                        retry = null;
                        deadline.CancelAfter(MediaTimeout);
                    }
                    control = rtsp.ReadAsync(token);
                }
                else if (ready == retry)
                {
                    MediaTrace.Log.Packet($"WFD retry probe + IDR received={received} accepted={accepted}");
                    // 手机可能在 PLAY 后才开始接收探测。仅补发一次，不延长首包期限。
                    retry = null;
                    await ProbeAsync(rtp, rtcp, session.Media!, token).ConfigureAwait(false);
                    await session.RequestIdrAsync(token).ConfigureAwait(false);
                    session.Media!.DeferFeedback(Environment.TickCount64);
                }
                else if (ready == deferredRecovery)
                {
                    deferredRecovery = null;
                    await RecoverAsync(false).ConfigureAwait(false);
                }
                else if (ready == reports)
                {
                    var report = await reports.ConfigureAwait(false);
                    var sender = (IPEndPoint)report.RemoteEndPoint;
                    if (session.Media is { } stream &&
                        stream.AcceptSenderReport(sender, rtcpBuffer.AsSpan(0, report.ReceivedBytes)))
                        await TrySendUdpAsync(rtcp, ReceiverReport, sender, token).ConfigureAwait(false);
                    reports = ReadUdpAsync(rtcp, rtcpBuffer);
                }
                else
                {
                    var packet = await media.ConfigureAwait(false);
                    var sender = (IPEndPoint)packet.RemoteEndPoint;
                    received++;
                    var now = Environment.TickCount64;
                    if (session.Playing && session.Media!.TryRead(sender, rtpBuffer.AsMemory(0, packet.ReceivedBytes),
                        now, out var payload, out var requestIdr))
                    {
                        accepted++;
                        bytes += payload.Length;
                        if (accepted == 1)
                            MediaTrace.Log.Packet($"RTP first port={sender.Port} pt={rtpBuffer[1] & 127} payload={payload.Length}");
                        retry = null;
                        deadline.CancelAfter(MediaTimeout);
                        onTransportStream(payload);
                        await RecoverAsync(requestIdr).ConfigureAwait(false);
                    }
                    if (now >= nextReport)
                    {
                        nextReport = now + 2000;
                        MediaTrace.Log.Packet($"RTP received={received} accepted={accepted} bytes={bytes} peer={session.Media?.ReceivedFromPeer} expectedPort={session.Media?.ReceivedOnExpectedPort}");
                    }
                    media = ReadUdpAsync(rtp, rtpBuffer);
                }
            }
        }
        finally
        {
            MediaTrace.Log.Packet($"WFD end playing={session.Playing} received={received} accepted={accepted} bytes={bytes}");
            await pending.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(control, media, reports).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
