using System.Threading.Channels;
using Hyperclix.Proto.Mirror;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCastTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private const string ScreenUpdatePort = "0505000000086328C438";
    // CAST 55，session_id=99，省略主屏编号，port=7236。
    private const string MirrorPort = "3705000000086318C438";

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
    public async Task OnlyUnambiguousDesktopEventFromStandbyCanOfferAScreen()
    {
        using var stop = new CancellationTokenSource(Deadline);
        var channel = new TestChannel();
        var offered = new List<ulong>();
        var protocol = new XiaomiCastProtocol(channel, prepareScreen: (id, _) => offered.Add(id));
        channel.Push("1206000000086110102001" + // 应用
                     "1206000000086210112002" + // 回执
                     "12080000000863101020012002" + // 原因重复
                     "12080000000864101020022800" + // 未知字段
                     "120F00000008FFFFFFFFFFFFFFFFFF0310102002" + // 会话号溢出
                     "120600");
        channel.Push("00000865");
        channel.Push("10102002120400000010102002"); // 跨包和缺省会话号
        var reading = protocol.ListenAsync(stop.Token);
        await protocol.ClaimAsync(reading, stop.Token);
        channel.Push("120600000008661010200205020000001807");
        Assert.IsInstanceOfType<ScreenUpdate>(await reading.WaitAsync(stop.Token));
        CollectionAssert.AreEqual(new ulong[] { 101, 0 }, offered);
        Assert.IsFalse(channel.HasMore);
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
    [DataRow(MirrorPort, 7236)]
    [DataRow("37080000000863100018FFFF03", 65535)] // 显式主屏与端口上界
    public async Task MirrorPortAloneBindsInputAndCloseToTheAllocatedDesktop(string frame, int expectedPort)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        var input = Channel.CreateBounded<ScreenInput>(4);
        var cast = session.RunAsync(playback.ReceiveAsync, stop.Token, input.Reader);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push(frame);
        Assert.AreEqual(expectedPort, await playback.Port.Task.WaitAsync(token));
        await input.Writer.WriteAsync(new ScreenInput.Pointer(ScreenPointerAction.Press, new(0, 0)), token);
        await channel.ExpectAsync("030400000008632001", token);
        await stop.CancelAsync();
        await channel.ExpectAsync("030400000008631801", token);
        await channel.ExpectAsync("0C020000000863", token);
        // 关闭期间忽略其他桌面的端口和 ON_HIDE，仍为本次桌面确认尺寸。
        channel.Push("3705000000086418C538" + "050400000008641803" + "05020000001801" + "05020000001803");
        await channel.ExpectAsync("050400000008632001", token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => cast.WaitAsync(token));
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    [DataRow("2E0400000008631801", true)]
    [DataRow("2E0400000008641801", false)]
    public async Task SplitMirrorPortChecksEarlyFocusAndKeepsOneStream(string earlyFocus, bool muted)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        var input = Channel.CreateBounded<ScreenInput>(4);
        var focus = Channel.CreateUnbounded<ScreenAudioFocus>();
        var cast = session.RunAsync(playback.ReceiveAsync, token, input.Reader);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push(earlyFocus + MirrorPort[..4]);
        channel.Push(MirrorPort[4..^2]);
        channel.Push(MirrorPort[^2..] + "0505000000086328C438" + MirrorPort + "05020000001801");
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(token));
        await channel.ExpectAsync("050400000008632001", token);
        await input.Writer.WriteAsync(new ScreenInput.SyncAudioFocus(focus.Writer), token);
        await channel.ExpectAsync("2E0400000008635801", token);
        Assert.AreEqual(new ScreenAudioFocus(0, muted), await focus.Reader.ReadAsync(token));

        // 迟到的端口、无关的创建通知及指向其他端口的尺寸变化都不能改写会话 99。
        channel.Push("3705000000086418C538" + "0505000000086428C438" + "05070000000864180128C538" +
            "05020000001801");
        await channel.ExpectAsync("050400000008632001", token);
        // 原流上的旋转切换至会话 100，清除旧焦点并向新桌面同步。
        channel.Push("050400000008641801" + "2E0400000008631801" + "050400000008641803");
        await channel.ExpectAsync("050400000008642001", token);
        await channel.ExpectAsync("2E0400000008645801", token);
        Assert.AreEqual(new ScreenAudioFocus(1, false), await focus.Reader.ReadAsync(token));
        await cast.WaitAsync(token);
        Assert.IsFalse(focus.Reader.TryPeek(out _));
        await focus.Reader.Completion.WaitAsync(token);
        Assert.AreEqual(1, playback.Starts);
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ClaimDuringHandshakeDoesNotReuseThePortFromTheStandbyPacket(bool samePacket)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new TestChannel { NextSendWait = handshake.Task };
        await using var session = new XiaomiCastSession(channel,
            handshakeReply: () => new ProtoHandshake { ControlVersion = 1 });
        var playback = new Playback();
        channel.Push("01050000001801220178" + (samePacket ? MirrorPort : ""));
        if (!samePacket) channel.Push(MirrorPort);
        var standby = session.ListenAsync();
        await channel.ExpectAsync("01020000001801", token);
        // 在发送握手应答期间领取。旧 55 无论紧随握手还是单独排队都须留在备用期。
        var cast = session.RunAsync(playback.ReceiveAsync, token);
        Assert.IsFalse(channel.HasMore);
        handshake.SetResult();
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push("0505000000082A28C538" + "05020000001803");
        await cast.WaitAsync(token);
        Assert.AreEqual(7237, await playback.Port.Task.WaitAsync(token));
        Assert.IsTrue(standby.IsCompletedSuccessfully);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task ClaimKeepsTheFirstMirrorPortReceivedByAnAlreadyPendingRead()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        var standby = session.ListenAsync();
        Assert.IsFalse(standby.IsCompleted);
        var cast = session.RunAsync(playback.ReceiveAsync, token);
        await channel.ExpectAsync("0C020000001804", token);
        channel.Push(MirrorPort + "05020000001803");
        await cast.WaitAsync(token);
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(token));
        Assert.AreEqual(1, playback.Starts);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task StandbyMirrorPortCannotOpenDesktopAndPendingScreenRequiresMatchingSession()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        channel.Push("3705000000086318C538" + "370500");
        var standby = session.ListenAsync();
        Assert.IsFalse(standby.IsCompleted);
        Assert.IsFalse(channel.HasMore);
        var cast = session.RunAsync(playback.ReceiveAsync, token);
        await channel.ExpectAsync("0C020000001804", token);
        // 接续备用期的半帧。类型 5 先指定会话 99，此后只有匹配的类型 55 可以分配端口。
        channel.Push("0000086318C538" + "050400000008631801" + "3705000000086418C538" + MirrorPort +
            "05020000001803");
        await channel.ExpectAsync("050400000008632001", token);
        await cast.WaitAsync(token);
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(token));
        Assert.IsTrue(playback.Stopped);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    public async Task MirrorPortAcceptsMaximumSessionAfterPortAndScreen()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        await using var channel = new TestChannel();
        var protocol = new XiaomiCastProtocol(channel);
        // 端口值 08 与会话字段标签相同，字段按 3、2、1 排列。
        channel.Push("370F0000001808100008FFFFFFFFFFFFFFFFFF01" + "0505000000082A28C438");
        var update = await protocol.ReadControlAsync(deadline.Token);
        Assert.IsTrue(update is UpdateMirrorPort { SessionId: ulong.MaxValue, Port: 8 });
    }

    [TestMethod]
    [DataRow("370300000018C538")] // 缺少会话
    [DataRow("3705000000080018C538")] // 零会话
    [DataRow("370E000000088080808080808080800318C538")] // 会话溢出后仍占十字节
    [DataRow("370E00000018C5380880808080808080808003")] // 会话在端口之后
    [DataRow("37070000000863100118C538")] // 副屏
    [DataRow("3708000000086312010118C538")] // 屏幕编号的线类型不符
    [DataRow("37020000000863")] // 缺少端口
    [DataRow("370400000008631800")] // 零端口
    [DataRow("3706000000086318808004")] // 65536
    [DataRow("3708000000086318C5B8808010")] // 截断至 uint32 后会变为 7237
    [DataRow("37070000000863180118C538")] // 重复端口
    [DataRow("3704000000086318C5")] // 正文内的 varint 截断
    public async Task InvalidMirrorPortAllowsLegacyAllocationAndLatePortCannotReplaceIt(string invalid)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        channel.Push(invalid + "0505000000082A28C438" + MirrorPort + "05020000001801" + "05020000001803");
        await session.RunAsync(playback.ReceiveAsync, token).WaitAsync(token);
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(token));
        Assert.AreEqual(1, playback.Starts);
        await channel.ExpectAsync("0C020000001804", token);
        await channel.ExpectAsync("0504000000082A2001", token);
        Assert.IsFalse(channel.HasMore);
    }

    [TestMethod]
    [DataRow(ScreenUpdatePort)]
    [DataRow("050300000028C438" + "05020000000863")] // 先分配端口，再补会话 99
    [DataRow(MirrorPort)]
    public async Task AssignedDesktopIgnoresForeignHideAndKeepsItsPortAcrossResize(string allocation)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        var playback = new Playback();
        // 会话 100 的 ON_HIDE、端口 7237 的关闭和尺寸变化都不能影响 99 的原流。
        channel.Push(allocation + "050400000008641803" + "05070000000863180328C538" +
            "05070000000864180128C538" + "0505000000086428C438" + "05020000001801");
        // 原端口上的尺寸变化切换到 100。此后忽略 99 的 ON_HIDE，缺省会话的确认沿用 100。
        channel.Push("05070000000864180128C438" + "050400000008631803" + "05020000001801" +
            "050400000008641803");
        await session.RunAsync(playback.ReceiveAsync, token).WaitAsync(token);
        Assert.AreEqual(7236, await playback.Port.Task.WaitAsync(token));
        Assert.AreEqual(1, playback.Starts);
        Assert.IsTrue(playback.Stopped);
        await channel.ExpectAsync("0C020000001804", token);
        Assert.IsTrue(channel.HasMore, "其他桌面的 ON_HIDE 提前结束了投屏。");
        await channel.ExpectAsync("050400000008632001", token);
        await channel.ExpectAsync("050400000008642001", token);
        await channel.ExpectAsync("050400000008642001", token);
        Assert.IsFalse(channel.HasMore);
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
    [DataRow(MirrorPort, "050400000008631803")] // CLOSE_SCREEN 指向的原会话 99
    [DataRow(MirrorPort, "050400000008641803")] // 尺寸变化后的当前会话 100
    [DataRow(ScreenUpdatePort, "050400000008631803")]
    [DataRow(ScreenUpdatePort, "050400000008641803")]
    public async Task MirrorPortCloseAcceptsOriginalOrResizedSessionHide(string allocation, string hide)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var channel = new TestChannel();
        await using var session = new XiaomiCastSession(channel);
        channel.Push(allocation);
        var cast = session.RunAsync((_, _) => Task.CompletedTask, token);
        await channel.ExpectAsync("0C020000001804", token);
        await channel.ExpectAsync("0C020000000863", token);
        // 切换会话后，其他会话和错误端口的 ON_HIDE 均须忽略。有效回执后的尺寸帧不再应答。
        channel.Push("050400000008641801" + "050400000008651803" + "05070000000863180328C538" +
            "05020000001801" + hide + "05020000001801" + "05020000001803");
        await cast.WaitAsync(token);
        await channel.ExpectAsync("050400000008642001", token);
        await channel.ExpectAsync("050400000008642001", token);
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
    [DataRow("3701000001")]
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
        internal int Starts { get; private set; }
        internal bool Stopped { get; private set; }

        internal async Task ReceiveAsync(int port, CancellationToken token)
        {
            Starts++;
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
        internal Task? NextSendWait { get; set; }

        internal void Push(string hex) => _incoming.Writer.TryWrite(Convert.FromHexString(hex));

        internal async Task ExpectAsync(string hex, CancellationToken token) =>
            Assert.AreEqual(hex, Convert.ToHexString(await _outgoing.Reader.ReadAsync(token)));

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            await _outgoing.Writer.WriteAsync(data.ToArray(), token);
            if (NextSendWait is { } wait)
            {
                NextSendWait = null;
                await wait.WaitAsync(token);
            }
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
