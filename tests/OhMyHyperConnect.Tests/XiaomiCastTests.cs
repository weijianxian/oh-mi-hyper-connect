using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCastTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    [TestMethod]
    public void CastUserInfoOmitsTheEmptyOptionalPayloadAndPreservesTheWindowsPlatform()
    {
        const string header = "080212106F72672E78636F6E6E6563742E6C6162";
        var cast = XiaomiLyraProtocol.EncodeServiceRequestUserData(XiaomiLyraProtocol.CastService, []);
        Assert.AreEqual(header + "3001", Convert.ToHexString(cast));
        var file = XiaomiLyraProtocol.EncodeServiceRequestUserData(XiaomiLyraProtocol.ShareTransferService, "x"u8);
        Assert.AreEqual(header + "2201783001", Convert.ToHexString(file));
        Assert.IsEmpty(XiaomiLyraProtocol.EncodeServiceRequestUserData(XiaomiLyraProtocol.NetworkingService, []));
    }

    [TestMethod]
    public async Task DesktopReaderSkipsOtherScreensAndAcknowledgementsAcrossPacketBoundaries()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var protocol = new XiaomiCastProtocol(channel);
        channel.Push("00000000001203000000AB");
        channel.Push("CDEF0505000000100128C4380505000000200128C4380505");
        channel.Push("000000082A28");
        channel.Push("C43805020000001803");
        var desktop = await protocol.ReadDesktopAsync(stop.Token);
        Assert.AreEqual(42UL, desktop.SessionId);
        Assert.AreEqual(7236U, desktop.Port);
        Assert.AreEqual(3U, (await protocol.ReadDesktopAsync(stop.Token)).Configuration);
    }

    [TestMethod]
    public async Task RotationAcknowledgesTheDesktopAndPhoneCanEndItWithoutAnEcho()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var playback = new Playback();
        var cast = new XiaomiCastSession(channel).RunAsync(playback.ReceiveAsync, stop.Token);
        await channel.ExpectAsync("0C020000001804", stop.Token);
        channel.Push("0505000000082A28C43805020000001801");
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(stop.Token));
        await channel.ExpectAsync("0504000000082A2001", stop.Token);
        channel.Push("0504000000082B1801");
        await channel.ExpectAsync("0504000000082B2001", stop.Token);
        await channel.ExpectAsync("0000000000", stop.Token);
        channel.Push("05020000001803");
        await cast.WaitAsync(stop.Token);
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task HideBeforePortAssignmentFailsCreationWithoutSendingClose()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        // 确认尺寸后，手机在分配端口前结束请求。ON_HIDE 自带的端口也不能启用。
        channel.Push("0504000000082A1801" + "0505000000180328C438");
        var cast = new XiaomiCastSession(channel).RunAsync(UnexpectedVideoAsync, stop.Token);
        await Assert.ThrowsAsync<ScreenConnectionException>(() => cast.WaitAsync(stop.Token));
        await channel.ExpectAsync("0C020000001804", stop.Token);
        await channel.ExpectAsync("0504000000082A2001", stop.Token);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task LimitUpdateAfterAssignmentKeepsTheSameDesktopUntilHide()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var playback = new Playback();
        var cast = new XiaomiCastSession(channel).RunAsync(playback.ReceiveAsync, stop.Token);
        await channel.ExpectAsync("0C020000001804", stop.Token);
        channel.Push("0507000000082A180128C438" + "050400000018076001" + "05020000001801");
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(stop.Token));
        await channel.ExpectAsync("0504000000082A2001", stop.Token);
        await channel.ExpectAsync("0504000000082A2001", stop.Token);
        Assert.IsFalse(playback.Stopped);
        channel.Push("05020000001803");
        await cast.WaitAsync(stop.Token);
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task ClosingAcknowledgesSplitSizeUpdatesUntilHideWithoutRestartingVideo()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        channel.Push("0505000000082A28C438" + "050400");
        var starts = 0;
        var cast = new XiaomiCastSession(channel).RunAsync((_, _) =>
        {
            starts++;
            return Task.CompletedTask;
        }, stop.Token);
        await channel.ExpectAsync("0C020000001804", stop.Token);
        await channel.ExpectAsync("0C02000000082A", stop.Token);
        // 续上跨包的尺寸帧，切换到会话 43，下一帧沿用该会话。
        channel.Push("0000082B1801" + "0505000000180128C438" + "05020000001803");
        await cast.WaitAsync(stop.Token);
        await channel.ExpectAsync("0504000000082B2001", stop.Token);
        await channel.ExpectAsync("0504000000082B2001", stop.Token);
        Assert.AreEqual(1, starts);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task CancellingAfterAssignmentWaitsForThePartialHideReply()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var channel = new TestChannel();
        var playback = new Playback();
        var cast = new XiaomiCastSession(channel).RunAsync(playback.ReceiveAsync, stop.Token);
        await channel.ExpectAsync("0C020000001804", deadline.Token);
        channel.Push("0505000000082A28C438050200");
        await playback.Port.Task.WaitAsync(deadline.Token);
        await stop.CancelAsync();
        await channel.ExpectAsync("0C02000000082A", deadline.Token);
        Assert.IsFalse(cast.IsCompleted);
        channel.Push("00001803");
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => cast.WaitAsync(deadline.Token));
        Assert.AreEqual(stop.Token, error.CancellationToken);
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task CancellationBeforeAllocationDoesNotCloseAnotherScreen()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var channel = new TestChannel();
        var cast = new XiaomiCastSession(channel).RunAsync(UnexpectedVideoAsync, stop.Token);
        await channel.ExpectAsync("0C020000001804", deadline.Token);
        channel.Push("05020000001801");
        await channel.ExpectAsync("05020000002001", deadline.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cast.WaitAsync(deadline.Token));
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task LimitIsReportedWithoutAttemptingToTakeOverAnotherScreen()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var cast = new XiaomiCastSession(channel).RunAsync(UnexpectedVideoAsync, stop.Token);
        await channel.ExpectAsync("0C020000001804", stop.Token);
        channel.Push("05020000001807");
        await Assert.ThrowsAsync<ScreenLimitException>(() => cast.WaitAsync(stop.Token));
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    [DataRow("0501000001")] // 超过 16 MiB
    [DataRow("05FFFFFFFF")]
    [DataRow("050400000028808004")] // 端口 65536
    public async Task RejectsInvalidConfigurationBeforeStartingVideo(string input)
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        channel.Push(input);
        var cast = new XiaomiCastSession(channel).RunAsync(UnexpectedVideoAsync, stop.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => cast.WaitAsync(stop.Token));
        await channel.ExpectAsync("0C020000001804", stop.Token);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task ReceiverFailureStillClosesItsSessionAndPreservesOriginalError()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var error = new IOException("视频流断开");
        var cast = new XiaomiCastSession(channel).RunAsync((_, _) => Task.FromException(error), stop.Token);
        await channel.ExpectAsync("0C020000001804", stop.Token);
        channel.Push("050300000028C438");
        await channel.ExpectAsync("0C00000000", stop.Token);
        channel.Push("05020000001803");
        Assert.AreSame(error, await Assert.ThrowsAsync<IOException>(() => cast.WaitAsync(stop.Token)));
    }

    private static Task UnexpectedVideoAsync(int port, CancellationToken token) =>
        throw new AssertFailedException("手机尚未分配有效的桌面端口。");

    private sealed class Playback
    {
        internal TaskCompletionSource<int> Port { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Stopped { get; private set; }

        internal async Task ReceiveAsync(int port, CancellationToken token)
        {
            Port.SetResult(port);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Stopped = true; }
        }
    }

    private sealed class TestChannel : IXiaomiMediaChannel
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>();
        internal bool HasMore => _outgoing.Reader.TryPeek(out _);

        internal void Push(string hex) => _incoming.Writer.TryWrite(Convert.FromHexString(hex));

        internal async Task ExpectAsync(string hex, CancellationToken token) =>
            Assert.AreEqual(hex, Convert.ToHexString(await _outgoing.Reader.ReadAsync(token)));

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) =>
            _outgoing.Writer.WriteAsync(data.ToArray(), token).AsTask();

        public Task<byte[]> ReceiveAsync(CancellationToken token) => _incoming.Reader.ReadAsync(token).AsTask();

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            _outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
