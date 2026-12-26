using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Tests;

namespace OhMyHyperConnect.Transfer.Protocol;

[TestClass]
public sealed class WfdLoopbackTests
{
    private const string Url = "rtsp://127.0.0.1/wfd1.0/streamid=7";
    private const string Ok = "RTSP/1.0 200 OK";
    private const string Session = "Session: screen-1";

    [TestMethod]
    public async Task InvalidHandshakeReportsTheNegotiationStage()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var receiver = WfdReceiver.RunAsync(IPAddress.Loopback, IPAddress.Loopback,
            ((IPEndPoint)server.LocalEndpoint).Port, _ => Assert.Fail(), deadline.Token);
        using var source = await server.AcceptTcpClientAsync(deadline.Token);
        await source.GetStream().WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: bad\r\n\r\n"u8.ToArray(), deadline.Token);
        var error = await Assert.ThrowsAsync<ScreenConnectionException>(() => receiver.WaitAsync(deadline.Token));
        StringAssert.Contains(error.Message, "协商");
        Assert.IsInstanceOfType<InvalidDataException>(error.InnerException);
    }

    [TestMethod]
    public async Task CancellationDuringPartialHandshakePreservesCallerToken()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var receiver = WfdReceiver.RunAsync(IPAddress.Loopback, IPAddress.Loopback,
            ((IPEndPoint)server.LocalEndpoint).Port, _ => Assert.Fail(), stop.Token);
        using var source = await server.AcceptTcpClientAsync(deadline.Token);
        var partial = "GET_PARAMETER * RTSP/1.0\r\nCSeq: 1\r\nContent-Length: 40\r\n\r\nwfd_"u8.ToArray();
        await source.GetStream().WriteAsync(partial, deadline.Token);
        await stop.CancelAsync();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => receiver.WaitAsync(deadline.Token));
        Assert.AreEqual(stop.Token, error.CancellationToken);
    }

    [TestMethod]
    public async Task StartupRetryTargetsOnlySetupPortsAndRemappedStreamDeliversItsFirstKeyFrame()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var mapped = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var firstFrame = new TaskCompletionSource<H264Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var demuxer = new MpegTsDemuxer(frame => firstFrame.TrySetResult(frame));
        var receiver = WfdReceiver.RunAsync(IPAddress.Loopback, IPAddress.Loopback,
            ((IPEndPoint)server.LocalEndpoint).Port, data => demuxer.Push(data.Span), token);
        try
        {
            using var source = await server.AcceptTcpClientAsync(token);
            var stream = source.GetStream();
            var wire = new WfdRtsp(stream);
            var port = await NegotiateAsync(stream, wire, ((IPEndPoint)rtp.Client.LocalEndPoint!).Port,
                ((IPEndPoint)rtcp.Client.LocalEndPoint!).Port, token);
            var media = new IPEndPoint(IPAddress.Loopback, port);
            var reports = new IPEndPoint(IPAddress.Loopback, port + 1);
            var firstProbe = await rtp.ReceiveAsync(token);
            var firstReport = await rtcp.ReceiveAsync(token);

            // 模拟手机的 VPN 使用同一 IP 上的另一个 UDP 源端口。单个包不足以锁定端口。
            await mapped.SendAsync(WfdProtocolTests.Packet(1), media, token);
            var probe = await rtp.ReceiveAsync(token);
            var report = await rtcp.ReceiveAsync(token);
            Assert.AreEqual(media, probe.RemoteEndPoint);
            Assert.AreEqual(reports, report.RemoteEndPoint);
            CollectionAssert.AreEqual(firstProbe.Buffer, probe.Buffer);
            CollectionAssert.AreEqual(firstReport.Buffer, report.Buffer);
            var retry = await ExpectAsync(wire, $"SET_PARAMETER {Url} RTSP/1.0", 5, token);
            Assert.AreEqual("wfd_idr_request\r\n", retry.Body);
            await wire.WriteAsync(Ok, 5, Session, "", token);

            var keyFrame = WfdProtocolTests.Packet(10);
            MpegTsDemuxerTests.SampleKeyFramePacket().CopyTo(keyFrame, 12);
            await mapped.SendAsync(keyFrame, media, token);
            await mapped.SendAsync(WfdProtocolTests.Packet(11), media, token);
            await mapped.SendAsync(WfdProtocolTests.Packet(12), media, token);
            var frame = await firstFrame.Task.WaitAsync(token);
            Assert.IsTrue(frame.IsKeyFrame);
            Assert.AreEqual((1280, 720), (frame.Width, frame.Height));
            Assert.AreEqual(0, mapped.Available);
            await wire.WriteAsync($"TEARDOWN {Url} RTSP/1.0", 21, Session, "", token);
            await ExpectAsync(wire, Ok, 21, token);
            await receiver.WaitAsync(token);
        }
        finally
        {
            await deadline.CancelAsync();
            await receiver.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestMethod]
    public async Task ControlEofAfterPlayWithoutVideoReportsTheMissingUdpStream()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var receiver = WfdReceiver.RunAsync(IPAddress.Loopback, IPAddress.Loopback,
            ((IPEndPoint)server.LocalEndpoint).Port, _ => Assert.Fail(), token);
        using var source = await server.AcceptTcpClientAsync(token);
        var stream = source.GetStream();
        var wire = new WfdRtsp(stream);
        await NegotiateUntilSetupAsync(stream, wire, token);
        await wire.WriteAsync(Ok, 2, Session, "", token);
        await ExpectAsync(wire, $"PLAY {Url} RTSP/1.0", 3, token);
        await ConfirmPlayAsync(wire, token);
        source.Client.Shutdown(SocketShutdown.Send);
        var error = await Assert.ThrowsAsync<ScreenConnectionException>(() => receiver.WaitAsync(token));
        Assert.IsInstanceOfType<EndOfStreamException>(error.InnerException);
        StringAssert.Contains(error.Message, "UDP");
        StringAssert.Contains(error.Message, "局域网直连");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ScreenSessionReceivesOnlyNegotiatedMediaAndTearsDown(bool cancelLocally)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var serverRtp = ((IPEndPoint)rtp.Client.LocalEndPoint!).Port;
        var serverRtcp = ((IPEndPoint)rtcp.Client.LocalEndPoint!).Port;
        var delivered = Channel.CreateUnbounded<byte[]>();
        var receiver = WfdReceiver.RunAsync(IPAddress.Loopback, IPAddress.Loopback,
            ((IPEndPoint)server.LocalEndpoint).Port, data => delivered.Writer.TryWrite(data.ToArray()), stop.Token);
        try
        {
            using var source = await server.AcceptTcpClientAsync(token);
            Assert.AreEqual(IPAddress.Loopback, ((IPEndPoint)source.Client.RemoteEndPoint!).Address);
            var stream = source.GetStream();
            var wire = new WfdRtsp(stream);
            var (port, transport) = await NegotiateUntilSetupAsync(stream, wire, token);
            var media = new IPEndPoint(IPAddress.Loopback, port);
            var reports = new IPEndPoint(IPAddress.Loopback, port + 1);

            // SETUP 响应晚于首批 UDP。先从错误端口发一个合法 RTP 包，再从正确端口发媒体和 SR。
            var early = WfdProtocolTests.Packet(7);
            var senderReport = WfdProtocolTests.SenderReport(1);
            await rtcp.SendAsync(WfdProtocolTests.Packet(6), media, token);
            await rtp.SendAsync(early, media, token);
            await rtcp.SendAsync(senderReport, reports, token);
            await wire.WriteAsync($"GET_PARAMETER {Url} RTSP/1.0", 15, null, "", token);
            await ExpectAsync(wire, Ok, 15, token);
            Assert.IsFalse(delivered.Reader.TryPeek(out _));
            await AnswerSetupAsync(wire, transport, serverRtp, serverRtcp, token);

            // 在手机确认 PLAY 前，两个协商端口都应收到来自对应接收套接字的探测。
            var probe = await rtp.ReceiveAsync(token);
            Assert.AreEqual(media, probe.RemoteEndPoint);
            CollectionAssert.AreEqual(new byte[] { 0x80, 33, 0, 0, 0, 0, 0, 0, 0x58, 0x43, 0x4c, 0x42 }, probe.Buffer);
            var initialReport = await rtcp.ReceiveAsync(token);
            Assert.AreEqual(reports, initialReport.RemoteEndPoint);
            CollectionAssert.AreEqual(new byte[] { 0x80, 201, 0, 1, 0x58, 0x43, 0x4c, 0x42 }, initialReport.Buffer);
            var earlyReply = await rtcp.ReceiveAsync(token);
            Assert.AreEqual(reports, earlyReply.RemoteEndPoint);
            CollectionAssert.AreEqual(initialReport.Buffer, earlyReply.Buffer);

            // 让多包 TS（含 SPS、PPS 和 IDR）抢先到达，用一次 RTCP 往返确认接收循环仍在工作。
            var prefix = WfdProtocolTests.Packet(8, count: 2);
            var keyFrame = WfdProtocolTests.Packet(9);
            MpegTsDemuxerTests.SampleKeyFramePacket().CopyTo(keyFrame, 12);
            await rtp.SendAsync(prefix, media, token);
            await rtp.SendAsync(keyFrame, media, token);
            await rtcp.SendAsync(senderReport, reports, token);
            var reply = await rtcp.ReceiveAsync(token);
            Assert.AreEqual(reports, reply.RemoteEndPoint);
            CollectionAssert.AreEqual(initialReport.Buffer, reply.Buffer);
            Assert.IsFalse(delivered.Reader.TryPeek(out _));
            await ConfirmPlayAsync(wire, token);
            CollectionAssert.AreEqual(early[12..], await delivered.Reader.ReadAsync(token));
            CollectionAssert.AreEqual(prefix[12..], await delivered.Reader.ReadAsync(token));
            CollectionAssert.AreEqual(keyFrame[12..], await delivered.Reader.ReadAsync(token));

            // 即使不支持可选 IDR，仍需应答保活并交付后续 TS。
            await wire.WriteAsync("RTSP/1.0 451 Parameter Not Understood", 4, null, "", token);
            await wire.WriteAsync($"GET_PARAMETER {Url} RTSP/1.0", 20, Session, "", token);
            var keepAlive = await ExpectAsync(wire, Ok, 20, token);
            Assert.AreEqual("", keepAlive.Body);
            Assert.AreEqual("screen-1", keepAlive.Session);

            // 同一 IP 不同端口的合法包也必须丢弃。
            await rtcp.SendAsync(WfdProtocolTests.Packet(10), media, token);
            var first = WfdProtocolTests.Packet(10, count: 2);
            await rtp.SendAsync(first, media, token);
            CollectionAssert.AreEqual(first[12..], await delivered.Reader.ReadAsync(token));
            var next = WfdProtocolTests.Packet(12);
            await rtp.SendAsync(next, media, token);
            CollectionAssert.AreEqual(next[12..], await delivered.Reader.ReadAsync(token));
            var recovery = await ExpectAsync(wire, $"SET_PARAMETER {Url} RTSP/1.0", 5, token);
            Assert.AreEqual("wfd_idr_request\r\n", recovery.Body);
            await wire.WriteAsync(Ok, 5, Session, "", token);

            if (cancelLocally)
            {
                await stop.CancelAsync();
                var end = await ExpectAsync(wire, $"TEARDOWN {Url} RTSP/1.0", 6, token);
                Assert.AreEqual("screen-1", end.Session);
                await wire.WriteAsync(Ok, 6, Session, "", token);
                await Assert.ThrowsAsync<OperationCanceledException>(() => receiver.WaitAsync(token));
                Assert.IsTrue(receiver.IsCanceled);
            }
            else
            {
                await wire.WriteAsync($"TEARDOWN {Url} RTSP/1.0", 21, Session, "", token);
                await ExpectAsync(wire, Ok, 21, token);
                await receiver.WaitAsync(token);
                Assert.IsNull(await wire.ReadAsync(token));
            }
            Assert.IsFalse(delivered.Reader.TryRead(out _));
            using var releasedRtp = new UdpClient(media);
            using var releasedRtcp = new UdpClient(reports);
        }
        finally
        {
            await stop.CancelAsync();
            await receiver.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static async Task<int> NegotiateAsync(NetworkStream stream, WfdRtsp wire,
        int serverRtp, int serverRtcp, CancellationToken token)
    {
        var (port, transport) = await NegotiateUntilSetupAsync(stream, wire, token);
        await AnswerSetupAsync(wire, transport, serverRtp, serverRtcp, token);
        await ConfirmPlayAsync(wire, token);
        return port;
    }

    private static async Task<(int Port, string Transport)> NegotiateUntilSetupAsync(
        NetworkStream stream, WfdRtsp wire, CancellationToken token)
    {
        // 依据 HyperClix 37d8b46 (MIT) wfd/handlers.rs 构造本地投屏协商报文。
        await stream.WriteAsync("OPTIONS * RTSP/1.0\r\nCSeq: 11\r\nRequire: org.wfa.wfd1.0\r\n\r\n"u8.ToArray(), token);
        const string options = "RTSP/1.0 200 OK\r\nCSeq: 11\r\n" +
            "Public: org.wfa.wfd1.0, OPTIONS, GET_PARAMETER, SET_PARAMETER\r\nContent-Length: 0\r\n\r\n" +
            "OPTIONS * RTSP/1.0\r\nCSeq: 1\r\nRequire: org.wfa.wfd1.0\r\nContent-Length: 0\r\n\r\n";
        var bytes = new byte[options.Length];
        await stream.ReadExactlyAsync(bytes, token);
        Assert.AreEqual(options, Encoding.ASCII.GetString(bytes));
        await wire.WriteAsync(Ok, 1, "Public: org.wfa.wfd1.0, SETUP, PLAY, TEARDOWN", "", token);
        await wire.WriteAsync($"GET_PARAMETER {Url} RTSP/1.0", 12, null,
            "wfd_video_formats\r\nwfd_audio_codecs\r\nwfd_unknown\r\nwfd_client_rtp_ports\r\n", token);
        var caps = await ExpectAsync(wire, Ok, 12, token);
        var lines = caps.Body.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(3, lines.Length);
        Assert.AreEqual("wfd_video_formats: 28 00 03 1f 00000020 00000000 00000000 00 0000 0000 00 none none",
            lines[0]);
        Assert.AreEqual("wfd_audio_codecs: AAC 00000001 00", lines[1]);
        var port = int.Parse(lines[2].Split(' ')[2], CultureInfo.InvariantCulture);
        Assert.AreEqual(0, port % 2);
        Assert.AreEqual($"wfd_client_rtp_ports: RTP/AVP/UDP;unicast {port} 0 mode=play", lines[2]);

        await wire.WriteAsync($"SET_PARAMETER {Url} RTSP/1.0", 13, null,
            $"wfd_presentation_URL: {Url} none\r\n", token);
        await wire.WriteAsync($"SET_PARAMETER {Url} RTSP/1.0", 14, null, "wfd_trigger_method: SETUP\r\n", token);
        await ExpectAsync(wire, Ok, 13, token);
        await ExpectAsync(wire, Ok, 14, token);
        var setup = await ExpectAsync(wire, $"SETUP {Url} RTSP/1.0", 2, token);
        var transport = $"RTP/AVP/UDP;unicast;client_port={port}-{port + 1}";
        Assert.AreEqual(transport, setup.Transport);
        return (port, transport);
    }

    private static async Task AnswerSetupAsync(WfdRtsp wire, string transport,
        int serverRtp, int serverRtcp, CancellationToken token)
    {
        var header = $"Transport: {transport};server_port={serverRtp}-{serverRtcp}";
        await wire.WriteAsync(Ok, 2, $"{Session};timeout=60\r\n{header}", "", token);
        var play = await ExpectAsync(wire, $"PLAY {Url} RTSP/1.0", 3, token);
        Assert.AreEqual("screen-1", play.Session);
    }

    private static async Task ConfirmPlayAsync(WfdRtsp wire, CancellationToken token)
    {
        await wire.WriteAsync(Ok, 3, Session, "", token);
        var initial = await ExpectAsync(wire, $"SET_PARAMETER {Url} RTSP/1.0", 4, token);
        Assert.AreEqual("screen-1", initial.Session);
        Assert.AreEqual("wfd_idr_request\r\n", initial.Body);
    }

    private static async Task<WfdRtspMessage> ExpectAsync(
        WfdRtsp wire, string startLine, uint sequence, CancellationToken token)
    {
        var message = await wire.ReadAsync(token);
        Assert.IsNotNull(message);
        Assert.AreEqual(startLine, message.StartLine);
        Assert.AreEqual(sequence, message.CSeq);
        return message;
    }
}
