using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCastTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    [TestMethod]
    [DataRow(4, true, "0D40186000", 160)]
    [DataRow(4, false, "", 128)]
    [DataRow(21, true, "", 128)]
    public void OnlyWirelessPcAdvertisesWifiInThePhysicalLanHandshake(int deviceType, bool wireless,
        string wifiProto, int supportedMedium)
    {
        var frame = XiaomiLyraProtocol.EncodePhysicalSync("电脑", "12345678", "test", (uint)deviceType,
            XiaomiLyraProtocol.MediumLan, 1, wireless);
        var sync = XiaomiLyraProtocol.DecodePhysical(frame).SyncRequest!;
        Assert.AreEqual(128UL, sync.Medium);
        Assert.AreEqual(sync.Medium, sync.MediumDup);
        Assert.AreEqual((ulong)supportedMedium, sync.Device.SupportedMedium);
        Assert.AreEqual(wifiProto.Length != 0, sync.Device.HasWifiProto);
        Assert.AreEqual(wifiProto, Convert.ToHexString(sync.Device.WifiProto.Span));
    }

    [TestMethod]
    [DataRow(ScreenKey.Back, "040A000000082A1A04080418012801", "0408000000082A1A0208042801")]
    [DataRow(ScreenKey.Home, "040A000000082A1A04080318012801", "0408000000082A1A0208032801")]
    [DataRow(ScreenKey.RecentApps, "040B000000082A1A0508BB0118012801", "0409000000082A1A0308BB012801")]
    [DataRow(ScreenKey.VolumeUp, "040A000000082A1A04081818012801", "0408000000082A1A0208182801")]
    [DataRow(ScreenKey.VolumeDown, "040A000000082A1A04081918012801", "0408000000082A1A0208192801")]
    [DataRow(ScreenKey.Power, "040A000000082A1A04081A18012801", "0408000000082A1A02081A2801")]
    public void KeysUseAndroidCodesWithAnImplicitKeyUp(ScreenKey key, string down, string up)
    {
        Assert.AreEqual(down, Convert.ToHexString(XiaomiCastProtocol.Key(42, key, true)));
        Assert.AreEqual(up, Convert.ToHexString(XiaomiCastProtocol.Key(42, key, false)));
    }

    [TestMethod]
    public void MouseAndTextUseCanvasPixelsAndUtf8()
    {
        string Frame(ScreenPointerAction action, int x, int y) =>
            Convert.ToHexString(XiaomiCastProtocol.Pointer(42, action, new ScreenPoint(x, y)));

        Assert.AreEqual("0304000000082A2001", Frame(ScreenPointerAction.Press, 0, 0));
        Assert.AreEqual("0309000000082A2001286430C801", Frame(ScreenPointerAction.Press, 100, 200));
        Assert.AreEqual("030B000000082A18052001287830D201", Frame(ScreenPointerAction.Drag, 120, 210));
        Assert.AreEqual("0309000000082A1801287830D201", Frame(ScreenPointerAction.Release, 120, 210));
        Assert.AreEqual("0306000000082A18063801", Frame(ScreenPointerAction.ScrollUp, 0, 0));
        Assert.AreEqual("0306000000082A18073801", Frame(ScreenPointerAction.ScrollDown, 0, 0));
        Assert.AreEqual("0407000000082A2203E4B8AD", Convert.ToHexString(XiaomiCastProtocol.Text(42, "中")));
        Assert.AreEqual("0403000000220141", Convert.ToHexString(XiaomiCastProtocol.Text(0, "A")));
    }

    [TestMethod]
    public async Task InputRespectsRotationAndReleasesThePointerBeforeClose()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        await using var channel = new TestChannel();
        var playback = new Playback();
        var input = Channel.CreateUnbounded<ScreenInput>();
        var cast = new XiaomiCastSession(channel).RunAsync(playback.ReceiveAsync, stop.Token, input.Reader);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push("0505000000082A28C438050400");
        await playback.Port.Task.WaitAsync(token);
        await input.Writer.WriteAsync(new ScreenInput.Key(ScreenKey.Back), token);
        await channel.ExpectAsync("040A000000082A1A04080418012801", token);
        await channel.ExpectAsync("0408000000082A1A0208042801", token);
        // 输入穿插在拆开的尺寸更新中间，旧的读任务仍需继续消费后半帧。
        channel.Push("0000082B1801");
        await channel.ExpectAsync("0504000000082B2001", token);
        await input.Writer.WriteAsync(new ScreenInput.Pointer(ScreenPointerAction.Press, new(0, 0)), token);
        await channel.ExpectAsync("0304000000082B2001", token);
        await stop.CancelAsync();
        await channel.ExpectAsync("0304000000082B1801", token);
        await channel.ExpectAsync("0C02000000082B", token);
        channel.Push("05020000001803");
        await Assert.ThrowsAsync<OperationCanceledException>(() => cast.WaitAsync(token));
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task StoppingDuringPowerPressStillSendsKeyUpBeforeClose()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var channel = new TestChannel();
        var playback = new Playback();
        var input = Channel.CreateUnbounded<ScreenInput>();
        var cast = new XiaomiCastSession(channel).RunAsync(playback.ReceiveAsync, stop.Token, input.Reader);
        await channel.ExpectAsync("0C020000001804", deadline.Token);
        channel.Push("0505000000082A28C438");
        await playback.Port.Task.WaitAsync(deadline.Token);
        channel.AfterNextSend = stop.Cancel;
        await input.Writer.WriteAsync(new ScreenInput.Key(ScreenKey.Power), deadline.Token);
        await channel.ExpectAsync("040A000000082A1A04081A18012801", deadline.Token);
        await channel.ExpectAsync("0408000000082A1A02081A2801", deadline.Token);
        await channel.ExpectAsync("0C02000000082A", deadline.Token);
        channel.Push("05020000001803");
        await Assert.ThrowsAsync<OperationCanceledException>(() => cast.WaitAsync(deadline.Token));
    }

    [TestMethod]
    public async Task RotationReleasesOldPointerAndRejectsQueuedOrUnrenderedCoordinatesButKeepsKeys()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        await using var channel = new TestChannel();
        var input = Channel.CreateBounded<ScreenInput>(16);
        var playback = new Playback();
        var portrait = new ScreenInput.Pointer(ScreenPointerAction.Press, new(50, 2000), false);
        var landscape = new ScreenInput.Pointer(ScreenPointerAction.Press, new(5, 6), true);
        var cast = new XiaomiCastSession(channel).RunAsync((port, stop) =>
        {
            input.Writer.TryWrite(portrait);
            input.Writer.TryWrite(new ScreenInput.Key(ScreenKey.Back));
            return playback.ReceiveAsync(port, stop);
        }, token, input.Reader);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push("0505000000082A28C438" + "0506000000082B18017001");
        await channel.ExpectAsync("0504000000082B2001", token);
        await channel.ExpectAsync("040A000000082B1A04080418012801", token);
        await channel.ExpectAsync("0408000000082B1A0208042801", token);
        await input.Writer.WriteAsync(portrait, token);
        await input.Writer.WriteAsync(landscape, token);
        await channel.ExpectAsync("0308000000082B200128053006", token);
        channel.Push("0506000000082C18017000");
        await channel.ExpectAsync("0308000000082B180128053006", token);
        await channel.ExpectAsync("0504000000082C2001", token);
        channel.Push("05020000001803");
        await cast.WaitAsync(token);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task BurstCoalescesOnlyConsecutiveDragPoints()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        await using var channel = new TestChannel();
        var input = Channel.CreateBounded<ScreenInput>(16);
        input.Writer.TryWrite(new ScreenInput.Pointer(ScreenPointerAction.Press, new(0, 0)));
        input.Writer.TryWrite(new ScreenInput.Pointer(ScreenPointerAction.Drag, new(1, 2)));
        input.Writer.TryWrite(new ScreenInput.Pointer(ScreenPointerAction.Drag, new(3, 4)));
        input.Writer.TryWrite(new ScreenInput.Pointer(ScreenPointerAction.Release, new(5, 6)));
        var cast = new XiaomiCastSession(channel).RunAsync(new Playback().ReceiveAsync, token, input.Reader);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push("0505000000082A28C438");
        await channel.ExpectAsync("0304000000082A2001", token);
        await channel.ExpectAsync("030A000000082A1805200128033004", token);
        await channel.ExpectAsync("0308000000082A180128053006", token);
        channel.Push("05020000001803");
        await cast.WaitAsync(token);
    }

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
    public async Task CastFrameKeptAcrossSubscriptionChangeCannotReachTheNextInbox()
    {
        using var stop = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var old = Channel.CreateUnbounded<XiaomiNotifications.Packet>();
        var current = old;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protocol = new XiaomiCastProtocol(channel, () =>
        {
            var writer = current.Writer;
            started.TrySetResult();
            return writer;
        });
        channel.Push("0A0300");
        var desktop = protocol.ReadDesktopAsync(stop.Token);
        await started.Task.WaitAsync(stop.Token);
        current = Channel.CreateUnbounded<XiaomiNotifications.Packet>();
        old.Writer.Complete();
        channel.Push("00003A01410A030000003A014205020000001803");
        Assert.AreEqual(3U, (await desktop).Configuration);
        Assert.IsTrue(current.Reader.TryRead(out var next));
        Assert.IsTrue(next.IsCast);
        Assert.AreEqual("3A0142", Convert.ToHexString(next.Data));
        Assert.IsFalse(current.Reader.TryPeek(out _));
        Assert.IsFalse(old.Reader.TryPeek(out _));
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
        internal Action? AfterNextSend { get; set; }

        internal void Push(string hex) => _incoming.Writer.TryWrite(Convert.FromHexString(hex));

        internal async Task ExpectAsync(string hex, CancellationToken token) =>
            Assert.AreEqual(hex, Convert.ToHexString(await _outgoing.Reader.ReadAsync(token)));

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            await _outgoing.Writer.WriteAsync(data.ToArray(), token);
            var sent = AfterNextSend;
            AfterNextSend = null;
            sent?.Invoke();
            token.ThrowIfCancellationRequested();
        }

        public Task<byte[]> ReceiveAsync(CancellationToken token) => _incoming.Reader.ReadAsync(token).AsTask();

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            _outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
