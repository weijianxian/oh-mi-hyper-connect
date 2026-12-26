using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace OhMyHyperConnect.Transfer.Protocol;

[TestClass]
public sealed class WfdProtocolTests
{
    private static readonly IPEndPoint Sender = new(IPAddress.Loopback, 5000);

    [TestMethod]
    public async Task RtspSeparatesSplitAndPipelinedMessagesByByteLength()
    {
        var bytes = Encoding.UTF8.GetBytes(
            "SET_PARAMETER * RTSP/1.0\r\ncSeQ: 8\r\ncontent-length: 6\r\n\r\n投屏" +
            "RTSP/1.0 200 OK\r\nCSeq: 9\r\nSession: abc;timeout=60\r\n\r\n");
        foreach (var chunk in new[] { 1, 7, bytes.Length })
        {
            using var stream = new ChunkedStream(bytes, chunk);
            var rtsp = new WfdRtsp(stream);
            var first = await rtsp.ReadAsync(default);
            Assert.IsNotNull(first);
            Assert.AreEqual(8u, first.CSeq);
            Assert.AreEqual("投屏", first.Body);
            var second = await rtsp.ReadAsync(default);
            Assert.IsNotNull(second);
            Assert.AreEqual(9u, second.CSeq);
            Assert.AreEqual("abc;timeout=60", second.Session);
            Assert.IsNull(await rtsp.ReadAsync(default));
        }
    }

    [TestMethod]
    public async Task RtspRejectsAmbiguousOversizedAndTruncatedMessages()
    {
        const string head = "RTSP/1.0 200 OK\r\nCSeq: 1\r\n";
        foreach (var text in new[]
        {
            new string('a', 65541),
            head + "Content-Length: 1048577\r\n\r\n",
            head + "Content-Length: -1\r\n\r\n",
            head + "Content-Length: 2\r\ncontent-length: 3\r\n\r\n",
            head + "CSEQ: 2\r\n\r\n",
        })
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));
            await Assert.ThrowsAsync<InvalidDataException>(() => new WfdRtsp(stream).ReadAsync(default));
        }
        using var partial = new MemoryStream(Encoding.ASCII.GetBytes(head + "Content-Length: 5\r\n\r\nhel"));
        await Assert.ThrowsAsync<EndOfStreamException>(() => new WfdRtsp(partial).ReadAsync(default));
    }

    [TestMethod]
    public async Task SetupRequiresMatchingResponseAndNonemptySession()
    {
        using var output = new MemoryStream();
        var session = new WfdSession(new WfdRtsp(output), Sender, 6000,
            (_, _) => throw new AssertFailedException("无效的 SETUP 不应触发 UDP 探测。"));
        var trigger = new WfdRtspMessage("SET_PARAMETER * RTSP/1.0", 10, null, null,
            "wfd_trigger_method: SETUP\r\n");
        await session.HandleAsync(trigger, default);
        var response = new WfdRtspMessage("RTSP/1.0 200 OK", 2, null, null, "");
        await Assert.ThrowsAsync<InvalidDataException>(() => session.HandleAsync(response, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.HandleAsync(response with { CSeq = 1, Session = " ;timeout=30" }, default));
        Assert.IsFalse(session.Playing);
    }

    [TestMethod]
    public void SetupOnlyUsesExplicitServerPortsOnTheAuthenticatedAddress()
    {
        const string transport = "RTP/AVP;unicast;source=127.0.0.2;client_port=6000-6001";
        var unspecified = new WfdRtp(Sender.Address, transport);
        Assert.IsNull(unspecified.RtpEndpoint);
        Assert.IsNull(unspecified.RtcpEndpoint);
        Assert.IsTrue(unspecified.TryRead(Sender, Packet(1), 0, out _, out _));
        Assert.IsTrue(unspecified.AcceptSenderReport(new IPEndPoint(Sender.Address, 5001), SenderReport(1)));
        Assert.IsNull(unspecified.RtpEndpoint);
        Assert.IsNull(unspecified.RtcpEndpoint);
        var single = new WfdRtp(Sender.Address, transport + ";server_port=5000");
        Assert.AreEqual(Sender, single.RtpEndpoint);
        Assert.IsNull(single.RtcpEndpoint);
        Assert.Throws<InvalidDataException>(() => new WfdRtp(Sender.Address, transport + ";server_port=5000-0"));
        Assert.Throws<InvalidDataException>(() => new WfdRtp(Sender.Address, "RTP/AVP/TCP;server_port=5000"));
    }

    [TestMethod]
    public void RtpStripsCsrcExtensionMarkerAndPaddingAndValidatesEveryTsPacket()
    {
        var rtp = new WfdRtp(Sender.Address, null);
        var ts = Packet(1, count: 2)[12..];
        byte[] packet =
        [
            0xb1, 0xa1, 0, 1, 0, 0, 0, 1, 0, 0, 0, 2, // P、X、一个 CSRC、M、PT 33
            0, 0, 0, 3, 0xbe, 0xde, 0, 1, 1, 2, 3, 4, // CSRC 和一个扩展字
            .. ts, 0, 0, 0, 4,
        ];
        var damaged = packet.ToArray();
        damaged[24 + 188] = 0;
        Assert.IsFalse(rtp.TryRead(Sender, damaged, 0, out _, out _));
        Assert.IsTrue(rtp.TryRead(Sender, packet, 0, out var payload, out var idr));
        Assert.IsFalse(idr);
        CollectionAssert.AreEqual(ts, payload.ToArray());
        Assert.AreEqual<ReadOnlyMemory<byte>>(packet.AsMemory(24, 376), payload);
    }

    [TestMethod]
    public void InvalidRtpCannotPinThePeerOrAdvanceSequence()
    {
        var rtp = new WfdRtp(Sender.Address, null);
        var other = new IPEndPoint(Sender.Address, 5010);
        var valid = Packet(10);
        byte[][] invalid =
        [
            valid[..11], valid[..12], valid[..^1], [0x40, .. valid[1..]],
            [0x8f, .. valid[1..12]], [0x90, .. valid[1..12], 0, 0, 0xff, 0xff],
            [0xa0, .. valid[1..], 0], [0xa0, .. valid[1..], 255],
            [.. valid[..12], 0, .. valid[13..]],
        ];
        foreach (var bytes in invalid)
            Assert.IsFalse(rtp.TryRead(other, bytes, 0, out _, out _));
        Assert.IsFalse(rtp.TryRead(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 5000), valid, 0, out _, out _));
        Assert.IsFalse(rtp.ReceivedMedia);
        Assert.IsTrue(rtp.TryRead(Sender, valid, 0, out _, out _));
        Assert.IsTrue(rtp.ReceivedMedia);
        Assert.IsFalse(rtp.TryRead(other, Packet(11), 0, out _, out _));
        Assert.IsTrue(rtp.TryRead(Sender, Packet(11), 0, out _, out var idr));
        Assert.IsFalse(idr);
    }

    [TestMethod]
    public void FirstPacketDiagnosticsOnlyTrackTheAuthenticatedPhone()
    {
        var rtp = new WfdRtp(Sender.Address, "RTP/AVP/UDP;unicast;server_port=5000-5001");
        var otherDevice = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 5000);
        Assert.IsFalse(rtp.TryRead(otherDevice, Packet(1), 0, out _, out _));
        Assert.IsFalse(rtp.ReceivedFromPeer);
        StringAssert.Contains(WfdReceiver.FirstPacketFailure(rtp), "VPN");
        StringAssert.Contains(WfdReceiver.FirstPacketFailure(rtp), "防火墙");
        Assert.IsFalse(rtp.TryRead(new IPEndPoint(Sender.Address, 5010), Packet(1), 0, out _, out _));
        Assert.IsTrue(rtp.ReceivedFromPeer);
        Assert.IsFalse(rtp.ReceivedOnExpectedPort);
        StringAssert.Contains(WfdReceiver.FirstPacketFailure(rtp), "源端口");
        Assert.IsFalse(rtp.TryRead(Sender, Packet(1)[..12], 0, out _, out _));
        Assert.IsTrue(rtp.ReceivedOnExpectedPort);
        Assert.IsFalse(rtp.ReceivedMedia);
        StringAssert.Contains(WfdReceiver.FirstPacketFailure(rtp), "无法识别 RTP");
        Assert.IsTrue(rtp.TryRead(Sender, Packet(1), 0, out _, out _));
        Assert.IsTrue(rtp.ReceivedMedia);
    }

    [TestMethod]
    public void RemappedRtpPreservesEarlyTsAcrossWrapAndPinsOnlyTheReceivePort()
    {
        const uint source = 0xabcdef01;
        var rtp = new WfdRtp(Sender.Address, "RTP/AVP;unicast;server_port=5000-5001;SSRC=AbCdEf01");
        var mapped = new IPEndPoint(Sender.Address, 35000);
        var first = Packet(65534, source, count: 2);
        var second = Packet(65535, source);
        var third = Packet(0, source);
        byte[] expected = [.. first[12..], .. second[12..], .. third[12..]];
        Assert.IsFalse(rtp.TryRead(mapped, first, 0, out var pending, out var idr));
        Assert.IsTrue(pending.IsEmpty);
        Assert.IsFalse(idr);
        Array.Clear(first); // 模拟接收套接字复用缓冲区。
        Assert.IsFalse(rtp.TryRead(mapped, second, 10, out _, out _));
        Assert.IsFalse(rtp.TryRead(mapped, second, 11, out _, out _));
        Assert.IsFalse(rtp.ReceivedMedia);
        Assert.IsTrue(rtp.TryRead(mapped, third, 20, out var payload, out idr));
        Assert.IsFalse(idr);
        CollectionAssert.AreEqual(expected, payload.ToArray());
        Assert.IsTrue(rtp.ReceivedMedia);
        Assert.AreEqual(Sender, rtp.RtpEndpoint);
        Assert.AreEqual(new IPEndPoint(Sender.Address, 5001), rtp.RtcpEndpoint);

        Assert.IsFalse(rtp.TryRead(mapped, third, 21, out _, out _));
        Assert.IsFalse(rtp.TryRead(Sender, Packet(1, source), 22, out _, out _));
        Assert.IsFalse(rtp.TryRead(new IPEndPoint(Sender.Address, 35001), Packet(1, source), 23, out _, out _));
        Assert.IsFalse(rtp.TryRead(mapped, Packet(1, source: 2), 23, out _, out _));
        Assert.IsTrue(rtp.TryRead(mapped, Packet(1, source), 24, out _, out idr));
        Assert.IsFalse(idr);
        Assert.IsTrue(rtp.TryRead(mapped, Packet(3, source), 25, out _, out idr));
        Assert.IsTrue(idr);
    }

    [TestMethod]
    public void OnlyOneContinuousCandidateCanWinBeforeTheNegotiatedPort()
    {
        var rtp = new WfdRtp(Sender.Address, "RTP/AVP;unicast;server_port=5000-5001");
        var mapped = new IPEndPoint(Sender.Address, 35000);
        var other = new IPEndPoint(Sender.Address, 35001);
        void Pending(IPEndPoint sender, byte[] packet, long ms)
        {
            Assert.IsFalse(rtp.TryRead(sender, packet, ms, out var data, out var idr));
            Assert.IsTrue(data.IsEmpty);
            Assert.IsFalse(idr);
            Assert.IsFalse(rtp.ReceivedMedia);
        }

        Pending(mapped, Packet(1), 0);
        Pending(mapped, Packet(2), 1);
        Pending(other, Packet(3), 2);
        Pending(other, Packet(4), 3);
        Pending(other, Packet(5, source: 2), 4);
        Pending(other, Packet(6, source: 2), 5);
        var dynamicPayload = Packet(7, source: 2);
        dynamicPayload[1] = 96;
        Pending(other, dynamicPayload, 6);
        Pending(mapped, Packet(8), 7);
        Pending(mapped, Packet(9), 8);
        Pending(mapped, Packet(10), 1008);
        Pending(mapped, Packet(11), 1009);
        var damaged = Packet(12, count: 2);
        damaged[12 + 188 + 3] = 0x30;
        damaged[12 + 188 + 4] = 183; // 适配字段占满整个 TS 包，却仍声称带有载荷。
        Pending(mapped, damaged, 1010);
        Pending(mapped, Packet(13), 1011);
        Pending(mapped, Packet(14), 1012);

        var negotiated = Packet(15);
        Assert.IsTrue(rtp.TryRead(Sender, negotiated, 1013, out var data, out _));
        CollectionAssert.AreEqual(negotiated[12..], data.ToArray());
        for (ushort i = 16; i <= 19; i++)
            Assert.IsFalse(rtp.TryRead(mapped, Packet(i), 1020, out _, out _));
    }

    [TestMethod]
    public void ConsecutivePacketsCannotOverridePeerAddressRtcpPortOrSignaledSource()
    {
        const string transport = "RTP/AVP/UDP;unicast;source=127.0.0.2;server_port=5000-5001";
        var mapped = new IPEndPoint(Sender.Address, 35000);
        var control = new IPEndPoint(Sender.Address, 5001);
        void RejectStream(WfdRtp rtp, IPEndPoint sender)
        {
            for (ushort i = 0; i < 4; i++)
                Assert.IsFalse(rtp.TryRead(sender, Packet(i), i, out _, out _));
            Assert.IsFalse(rtp.ReceivedMedia);
            Assert.AreEqual(Sender, rtp.RtpEndpoint);
        }

        var media = new WfdRtp(Sender.Address, transport);
        RejectStream(media, new IPEndPoint(IPAddress.Parse("127.0.0.2"), 35000));
        Assert.IsFalse(media.ReceivedFromPeer);
        RejectStream(media, control);
        RejectStream(new WfdRtp(Sender.Address, transport + ";ssrc=00000002"), mapped);
        RejectStream(new WfdRtp(Sender.Address, transport + ";ssrc=broken"), mapped);
        RejectStream(new WfdRtp(Sender.Address, transport + ";ssrc=00000001;ssrc=00000001"), mapped);
        Assert.IsTrue(media.AcceptSenderReport(control, SenderReport(2)));
        RejectStream(media, mapped);
        Assert.IsFalse(media.TryRead(mapped, Packet(4, source: 2), 4, out _, out _));
        Assert.IsFalse(media.TryRead(mapped, Packet(5, source: 2), 5, out _, out _));
        Assert.IsTrue(media.TryRead(mapped, Packet(6, source: 2), 6, out _, out _));
    }

    [TestMethod]
    public void RtpTracksWrapAndSsrcAndLimitsLossRecovery()
    {
        var rtp = new WfdRtp(Sender.Address, "RTP/AVP/UDP;unicast;server_port=5000-5001");
        bool Receive(ushort sequence, long ms, uint source = 1)
        {
            Assert.IsTrue(rtp.TryRead(Sender, Packet(sequence, source), ms, out _, out var requestIdr));
            return requestIdr;
        }

        Assert.IsFalse(Receive(65535, 0));
        Assert.IsFalse(Receive(0, 1));
        Assert.IsTrue(Receive(2, 2));
        Assert.IsFalse(rtp.TryRead(Sender, Packet(2), 3, out _, out _));
        Assert.IsFalse(rtp.TryRead(Sender, Packet(1), 4, out _, out _));
        Assert.IsFalse(Receive(3, 5));
        Assert.IsFalse(Receive(5, 601));
        Assert.IsTrue(Receive(7, 602));
        Assert.IsFalse(Receive(1000, 2000, source: 2));
    }

    [TestMethod]
    public void PlayerAndRtpLossShareAnIdrIntervalWithinOneStream()
    {
        var rtp = new WfdRtp(Sender.Address, null);
        Assert.IsTrue(rtp.TryRead(Sender, Packet(1), 0, out _, out _));
        Assert.IsTrue(rtp.TryRequestRecovery(100));
        Assert.IsTrue(rtp.TryRead(Sender, Packet(3), 110, out _, out var second));
        Assert.IsFalse(second);
        Assert.IsFalse(rtp.TryRequestRecovery(699));
        Assert.IsTrue(rtp.TryRead(Sender, Packet(5), 700, out _, out var third));
        Assert.IsTrue(third);
        Assert.IsFalse(rtp.TryRequestRecovery(701));
        Assert.IsTrue(rtp.TryRequestRecovery(1300));
        Assert.IsTrue(new WfdRtp(Sender.Address, null).TryRequestRecovery(1301));
    }

    [TestMethod]
    public void RtcpRequiresACompleteSenderReportFromTheNegotiatedPort()
    {
        var rtp = new WfdRtp(Sender.Address, "RTP/AVP/UDP;unicast;server_port=5000-5001");
        var control = new IPEndPoint(Sender.Address, 5001);
        var report = SenderReport(1);
        Assert.IsFalse(rtp.AcceptSenderReport(Sender, report));
        Assert.IsFalse(rtp.AcceptSenderReport(control, report[..^1]));
        Assert.IsTrue(rtp.AcceptSenderReport(control, report));
        report[0] = 0x81;
        Assert.IsFalse(rtp.AcceptSenderReport(control, report));
    }

    internal static byte[] SenderReport(uint source)
    {
        var report = new byte[28];
        report[0] = 0x80;
        report[1] = 200;
        report[3] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(report.AsSpan(4), source);
        return report;
    }

    internal static byte[] Packet(ushort sequence, uint source = 1, int count = 1)
    {
        var packet = new byte[12 + 188 * count];
        packet[0] = 0x80;
        packet[1] = 33;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), source);
        for (var i = 12; i < packet.Length; i += 188)
        {
            packet[i] = 0x47;
            packet[i + 3] = (byte)(0x10 | (sequence & 15));
        }
        return packet;
    }

    private sealed class ChunkedStream(byte[] bytes, int chunk) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }
}
