using System.Buffers.Binary;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class MpegTsDemuxerTests
{
    // 合成的 Annex B 样本。SPS 分别描述 Baseline 720p 和带裁剪的 High 横、竖屏。
    private static readonly byte[] Sps = [0, 0, 0, 1, 0x67, 0x42, 0xc0, 0x1f, 0xf4, 0x02, 0x80, 0x2d, 0xc8];
    private static readonly byte[] Landscape = [0, 0, 1, 0x67, 0x64, 0, 0x28, 0xac, 0xe8, 7, 0x80, 0x22, 0x7e, 0x54];
    private static readonly byte[] Portrait = [0, 0, 1, 0x67, 0x64, 0, 0x28, 0xac, 0xb4, 2, 0x20, 0x1e, 0x3c, 0xba];
    private static readonly byte[] Pps = [0, 0, 1, 0x68, 0xce, 0x3c, 0x80];
    private static readonly byte[] Idr = [0, 0, 0, 1, 0x65, 0x88, 0x84];
    private static readonly byte[] Predicted = [0, 0, 1, 0x41, 0x9a, 0x20];
    private static readonly byte[] KeyFrame = [.. Sps, .. Pps, .. Idr];

    internal static byte[] SampleKeyFramePacket(int counter = 0) => Packet(Pes(KeyFrame), counter);
    internal static byte[] SamplePredictedPacket(int counter) => Packet(Pes(Predicted), counter);

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void RecognizesFirstKeyFrameWhenVideoStreamIdIsInTheNextPacket(int split)
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame);
        var audio = Pes(Predicted);
        audio[3] = 0xc0;
        demuxer.Push(Packet(pes[..split], 15));
        demuxer.Push(Packet(audio[..3], 0, pid: 0x1100));
        demuxer.Push(Packet(audio[3..], 1, start: false, pid: 0x1100));
        demuxer.Push(Packet(pes[split..], 0, start: false));

        var first = frames.Single();
        Assert.IsTrue(first.IsKeyFrame);
        CollectionAssert.AreEqual(KeyFrame, first.Data);
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 0)]
    public void OnlyIgnoresIdenticalContinuationsOfASplitPesPrefix(int repeatedByte, int expectedFrames)
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame);
        demuxer.Push(Packet(pes[..1], 4));
        demuxer.Push(Packet(pes[1..2], 5, start: false));
        demuxer.Push(Packet([(byte)repeatedByte], 5, start: false));
        demuxer.Push(Packet(pes[2..], 6, start: false));

        Assert.AreEqual(expectedFrames, frames.Count);
    }

    [TestMethod]
    [DataRow(0x1011, 1)]
    [DataRow(0x120, 0)]
    public void DiscontinuityOnlyInvalidatesSplitPrefixesOnItsOwnPid(int interruptedPid, int expectedFrames)
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push(Packet(Pes(Predicted), 0, pid: 0x1011));
        var pes = Pes(KeyFrame);
        demuxer.Push(Packet(pes[..3], 0, pid: 0x120));

        var discontinuity = Packet([], 0, start: false, pid: interruptedPid);
        discontinuity[3] = 0x20; // 只有适配字段，无载荷
        discontinuity[5] = 0x80;
        demuxer.Push(discontinuity);
        demuxer.Push(Packet(pes[3..], 1, start: false, pid: 0x120));

        Assert.AreEqual(expectedFrames, frames.Count);
    }

    [TestMethod]
    public void RejectsBrokenPesPrefixWithoutSwitchingAwayFromCurrentVideo()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame);
        demuxer.Push(Packet(pes, 0));
        demuxer.Push(Packet(pes[..3], 4, pid: 0x120));
        demuxer.Push(Packet(pes[3..], 6, start: false, pid: 0x120));
        demuxer.Push(Packet(Pes(Predicted), 1));

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(Predicted, frames[1].Data);
    }

    [TestMethod]
    public void ReassemblesSplitHeaderAndSlicesAcrossReusedBuffers()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        byte[] data = [.. KeyFrame, .. new byte[220], .. Idr];
        var pes = Pes(data, 90_000);
        var first = Packet(pes[..7], 14);
        demuxer.Push(first);
        Array.Clear(first);

        var middle = Packet(pes[7..191], 15, start: false);
        var audio = Pes(KeyFrame);
        audio[3] = 0xc0;
        var adaptationOnly = Packet([], 15);
        adaptationOnly[3] = 0x2f;
        demuxer.Push([.. middle, .. Packet(audio, 2, pid: 0x1100), .. adaptationOnly, .. middle]);
        Assert.AreEqual(0, frames.Count);
        var last = Packet(pes[191..], 0, start: false);
        demuxer.Push(last);
        Array.Clear(last);

        var frame = frames.Single();
        CollectionAssert.AreEqual(data, frame.Data);
        Assert.AreEqual((1280, 720), (frame.Width, frame.Height));
        Assert.AreEqual(TimeSpan.Zero, frame.Timestamp);
        Assert.IsTrue(frame.IsKeyFrame);
        Assert.IsTrue(frame.Discontinuous);
    }

    [TestMethod]
    public void EndsUnboundedPesAtNextStartAndUnwrapsPts()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame, (1L << 33) - 900);
        pes[4] = pes[5] = 0;
        demuxer.Push(Packet(pes, 0));
        Assert.AreEqual(0, frames.Count);
        demuxer.Push(Packet(Pes(Predicted, 900), 1));

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(KeyFrame, frames[0].Data);
        CollectionAssert.AreEqual(Predicted, frames[1].Data);
        Assert.AreEqual(TimeSpan.FromMilliseconds(20), frames[1].Timestamp);
        Assert.AreEqual(TimeSpan.FromMilliseconds(20), frames[1].Duration);
        Assert.IsFalse(frames[1].IsKeyFrame);
        Assert.IsFalse(frames[1].Discontinuous);
    }

    [TestMethod]
    public void RequestsRecoveryOnlyAfterSeeingVideoSlicesAndClearsItAtTheFirstDecodableIdr()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        Assert.IsFalse(demuxer.NeedsKeyFrame);
        demuxer.Push(Packet(Pes(Sps), 0));
        Assert.IsFalse(demuxer.NeedsKeyFrame);
        demuxer.Push(Packet(Pes(Idr), 1)); // 尚缺 PPS，无法解码。
        Assert.IsTrue(demuxer.NeedsKeyFrame);
        demuxer.Push(Packet(Pes(Pps), 2));
        demuxer.Push(SamplePredictedPacket(3));
        Assert.IsTrue(demuxer.NeedsKeyFrame);
        Assert.AreEqual(0, frames.Count);

        demuxer.Push(Packet(Pes(Idr), 4));
        Assert.IsFalse(demuxer.NeedsKeyFrame);
        Assert.IsTrue(frames.Single().Discontinuous);
    }

    [TestMethod]
    [DataRow(CameraCodec.H264)]
    [DataRow(CameraCodec.Hevc)]
    public void CameraReportsMissingInitialAndLostReferenceFrames(CameraCodec codec)
    {
        byte[] parameters = codec == CameraCodec.H264 ? [.. Sps, .. Pps] :
            [0, 0, 1, 0x40, 1, 0x80, 0, 0, 1, 0x42, 1, 0x80, 0, 0, 1, 0x44, 1, 0x80];
        byte[] predicted = codec == CameraCodec.H264 ? Predicted : [0, 0, 1, 0x02, 1, 0x80];
        byte[] key = codec == CameraCodec.H264 ? Idr : [0, 0, 1, 0x26, 1, 0x80];
        var frames = new List<CameraFrame>();
        var video = new CameraVideoReader(codec, 1280, 720, frames.Add);
        video.RequireKeyFrame();
        video.ResetParameters();
        video.Read(parameters, null);
        Assert.IsFalse(video.NeedsKeyFrame);
        video.Read(predicted, null);
        Assert.IsTrue(video.NeedsKeyFrame);
        video.Read(key, null);
        Assert.IsFalse(video.NeedsKeyFrame);

        video.RequireKeyFrame();
        Assert.IsTrue(video.NeedsKeyFrame);
        video.Read(predicted, null);
        Assert.IsTrue(video.NeedsKeyFrame);
        video.Read(key, null);
        Assert.IsFalse(video.NeedsKeyFrame);
        Assert.AreEqual(2, frames.Count);
        Assert.IsTrue(frames.All(frame => frame.IsKeyFrame && frame.Discontinuous));
    }

    [TestMethod]
    public void WaitsForIdrAndRestoresSeparateParameterSets()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push([.. Packet(Pes(Idr), 0), .. Packet(Pes(Sps), 1), .. Packet(Pes(Pps), 2),
            .. Packet(Pes(Predicted), 3)]);
        Assert.AreEqual(0, frames.Count);
        demuxer.Push([.. Packet(Pes(Idr), 4), .. Packet(Pes(Predicted), 5)]);

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(KeyFrame, frames[0].Data);
        Assert.AreEqual(TimeSpan.TicksPerSecond / 30, frames[1].Timestamp.Ticks);
    }

    [TestMethod]
    public void InsertsMissingParametersAfterDelimiterAndTrimsPesStuffing()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        byte[] delimiter = [0, 0, 0, 1, 9, 0xf0];
        demuxer.Push(Packet(Pes(KeyFrame), 0));
        demuxer.Push(Packet([.. Pes([.. delimiter, .. Pps, .. Idr]), 0xff, 0xff], 1));
        demuxer.Push(Packet(Pes([.. delimiter, .. Sps, .. Idr]), 2));

        byte[] expected = [.. delimiter, .. KeyFrame];
        Assert.AreEqual(3, frames.Count);
        CollectionAssert.AreEqual(expected, frames[1].Data);
        CollectionAssert.AreEqual(expected, frames[2].Data);
    }

    [TestMethod]
    public void KeepsPredictedFramesWhenOnlyParameterStartCodesAndPaddingChange()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push(Packet(Pes(KeyFrame), 0));
        demuxer.Push(Packet(Pes(Sps[1..]), 1));
        demuxer.Push(Packet(Pes([0, .. Pps, 0, 0]), 2));
        demuxer.Push(Packet(Pes(Predicted), 3));

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(Predicted, frames[1].Data);
        Assert.IsFalse(frames[1].Discontinuous);
    }

    [TestMethod]
    public void ChangesCroppedDimensionsOnTheNextKeyFrame()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push(Packet(Pes([.. Landscape, .. Pps, .. Idr]), 0));
        demuxer.Push(Packet(Pes([.. Portrait, .. Pps, .. Predicted]), 1));
        demuxer.Push(Packet(Pes(Idr), 2));

        Assert.AreEqual(2, frames.Count);
        Assert.AreEqual((1920, 1080), (frames[0].Width, frames[0].Height));
        Assert.AreEqual((1080, 1920), (frames[1].Width, frames[1].Height));
        Assert.IsTrue(frames[1].Discontinuous);
        byte[] expected = [.. Portrait, .. Pps, .. Idr];
        CollectionAssert.AreEqual(expected, frames[1].Data);
    }

    [TestMethod]
    public void RecoversFirstIdrWhenLossWrapsTheCounterAndIgnoresItsDuplicate()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        // 上一帧占 16 个 TS 包，只收到首包。下一帧复用接收缓冲区，计数器也回到 7。
        var previous = Pes([.. Predicted, .. new byte[2800]]);
        var packet = Packet(previous[..184], 7);
        demuxer.Push(packet);
        Packet(Pes(KeyFrame), 7).CopyTo(packet, 0);
        demuxer.Push(packet);
        demuxer.Push(packet);
        demuxer.Push(Packet(Pes(Predicted), 8));

        Assert.AreEqual(2, frames.Count);
        CollectionAssert.AreEqual(KeyFrame, frames[0].Data);
        Assert.IsTrue(frames[0].Discontinuous);
        Assert.IsFalse(frames[1].Discontinuous);
        CollectionAssert.AreEqual(Predicted, frames[1].Data);
    }

    [TestMethod]
    public void DiscardsPartialIdrWhenContinuationsShareACounterButDifferInContent()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame);
        demuxer.Push(Packet(pes[..8], 5));
        demuxer.Push(Packet(pes[8..14], 6, start: false));
        demuxer.Push(Packet([0x55], 6, start: false));
        demuxer.Push(Packet(pes[14..], 7, start: false));
        demuxer.Push(Packet(Pes(Predicted), 8));
        Assert.AreEqual(0, frames.Count);

        demuxer.Push(Packet(Pes(KeyFrame), 9));
        CollectionAssert.AreEqual(KeyFrame, frames.Single().Data);
    }

    [TestMethod]
    public void DropsIncompletePesAndDependentFramesAfterPacketLoss()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push(Packet(Pes(KeyFrame), 0));
        var damaged = Pes([.. Predicted, .. new byte[400]]);
        demuxer.Push(Packet(damaged[..184], 1));
        demuxer.Push(Packet(damaged[368..], 3, start: false));
        Assert.IsTrue(demuxer.NeedsKeyFrame);
        demuxer.Push(Packet(Pes(Predicted), 4));
        Assert.IsTrue(demuxer.NeedsKeyFrame);
        demuxer.Push(Packet(Pes(Idr), 5));
        Assert.IsFalse(demuxer.NeedsKeyFrame);

        Assert.AreEqual(2, frames.Count);
        Assert.IsTrue(frames[1].Discontinuous);
        CollectionAssert.AreEqual(KeyFrame, frames[1].Data);
    }

    [TestMethod]
    public void ResetsContinuityOnDiscontinuityAndParametersOnPidChange()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        demuxer.Push(Packet(Pes(KeyFrame), 0));
        var restart = Packet(Pes(Predicted), 1);
        restart[5] = 0x80;
        demuxer.Push(restart);
        demuxer.Push(Packet(Pes(Idr), 2));
        demuxer.Push(Packet(Pes(Idr), 0, pid: 0x120));
        demuxer.Push(Packet(Pes([.. Portrait, .. Pps, .. Idr]), 1, pid: 0x120));

        Assert.AreEqual(3, frames.Count);
        Assert.IsTrue(frames[1].Discontinuous);
        Assert.AreEqual((1080, 1920), (frames[2].Width, frames[2].Height));
    }

    [TestMethod]
    public void DiscardsOversizedUnboundedPesAndAcceptsNextKeyFrame()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var pes = Pes(KeyFrame);
        pes[4] = pes[5] = 0;
        demuxer.Push(Packet(pes, 0));

        var continuation = Packet(new byte[184], 0, start: false);
        int counter = 1;
        while (counter * 184 <= 4 * 1024 * 1024 + 184)
        {
            continuation[3] = (byte)(0x10 | (counter & 15));
            demuxer.Push(continuation);
            counter++;
        }
        demuxer.Push(Packet(Pes(KeyFrame), counter & 15));
        CollectionAssert.AreEqual(KeyFrame, frames.Single().Data);
    }

    [TestMethod]
    public void RecoversAfterMalformedPacketsAndTruncatedParameters()
    {
        var frames = new List<H264Frame>();
        var demuxer = new MpegTsDemuxer(frames.Add);
        var badOffset = Packet(Pes(KeyFrame), 0);
        badOffset[4] = 255;
        var error = Packet(Pes(KeyFrame), 1);
        error[1] |= 0x80;
        var truncated = Pes(KeyFrame);
        truncated[8] = 250;
        var badPts = Pes(KeyFrame, 900);
        badPts[13] &= 0xfe;
        demuxer.Push([.. new byte[188], .. badOffset, .. error, .. Packet(truncated, 2), .. Packet(badPts, 3)]);
        demuxer.Push(Packet(Pes([0, 0, 1, 0x67, 0x64, 0, 0x1f, .. Pps, .. Idr]), 4));
        Assert.AreEqual(0, frames.Count);
        demuxer.Push(Packet(Pes(KeyFrame), 5));
        CollectionAssert.AreEqual(KeyFrame, frames.Single().Data);
    }

    private static byte[] Pes(byte[] data, long? pts = null)
    {
        byte[] header = [0, 0, 1, 0xe0, 0, 0, 0x84, 0, 0];
        if (pts is long value)
        {
            header[7] = 0x80;
            header[8] = 5;
            header = [.. header, (byte)(0x21 | ((value >> 29) & 0x0e)),
                (byte)(value >> 22), (byte)((value >> 14) | 1),
                (byte)(value >> 7), (byte)((value << 1) | 1)];
        }
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)(header.Length + data.Length - 6));
        return [.. header, .. data];
    }

    private static byte[] Packet(byte[] payload, int counter, bool start = true, int pid = 0x1011)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) | (start ? 0x40 : 0));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | counter);
        if (payload.Length < 184)
        {
            packet[3] |= 0x20;
            packet[4] = (byte)(183 - payload.Length);
        }
        payload.CopyTo(packet, 188 - payload.Length);
        return packet;
    }
}
