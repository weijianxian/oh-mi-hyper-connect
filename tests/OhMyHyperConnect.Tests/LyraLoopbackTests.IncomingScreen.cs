using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;
using CastPreparation = OhMyHyperConnect.Transfer.Protocol.XiaomiLyraClient.CastPreparation;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    private const string DesktopRequest = "1206000000086310102002";

    [TestMethod]
    public async Task ConfirmedLanInvitationWaitsForTheSecondDirectRejectionOnly()
    {
        // 回环地址不能冒充同网手机。在握手结果边界交错确认与第二次 52020。
        var token = _deadline.Token;
        var probe = new TaskCompletionSource<CastPreparation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = XiaomiLyraClient.WaitForDirectProbeAsync(probe.Task, default, token);
        Assert.IsFalse(waiting.IsCompleted);
        probe.SetResult(CastPreparation.DirectRejected);
        await waiting.WaitAsync(token);

        foreach (var result in new[] { CastPreparation.Standby, CastPreparation.Failed })
            await Assert.ThrowsAsync<ScreenConnectionException>(() =>
                XiaomiLyraClient.WaitForDirectProbeAsync(Task.FromResult(result), default, token));
    }

    [TestMethod]
    public async Task WithdrawingOrClosingWhileWaitingLeavesTheIncomingHandshakeAlone()
    {
        var token = _deadline.Token;
        var probe = new TaskCompletionSource<CastPreparation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var withdrawn = new CancellationTokenSource();
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = XiaomiLyraClient.WaitForDirectProbeAsync(probe.Task, withdrawn.Token, token);
        var second = XiaomiLyraClient.WaitForDirectProbeAsync(probe.Task, default, closed.Token);
        await withdrawn.CancelAsync();
        await Assert.ThrowsAsync<ScreenConnectionException>(() => first.WaitAsync(token));
        Assert.IsFalse(second.IsCompleted);
        await closed.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second.WaitAsync(token));
        Assert.IsFalse(probe.Task.IsCompleted);
        probe.SetResult(CastPreparation.DirectRejected);
    }

    [TestMethod]
    public void ScreenDuplicateWindowCoversTheSecondProbeAndExpiresForZeroSession()
    {
        var completed = Stopwatch.GetTimestamp();
        var retry = completed + Stopwatch.Frequency * 22 / 10;
        var next = completed + Stopwatch.Frequency * 4;
        var lan = new XiaomiLyraClient.CompletedScreenRequest(null, completed);
        Assert.IsTrue(lan.IsDuplicate(null, completed - 1)); // 拒绝前已到达的 SYNC，稍后才完成认证。
        Assert.IsTrue(lan.IsDuplicate(null, retry));
        Assert.IsFalse(lan.IsDuplicate(null, next));

        var zero = new XiaomiLyraClient.CompletedScreenRequest(0, completed);
        Assert.IsTrue(zero.IsDuplicate(0, retry));
        Assert.IsFalse(zero.IsDuplicate(99, retry));
        Assert.IsFalse(zero.IsDuplicate(0, next));
    }

    [TestMethod]
    public async Task IncomingScreenRequiresBothConfirmationAndClaimOnTheOriginalCast()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = CreateCameraPhone(issuer, pc.Uid);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token);
        await using var client = await connecting;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var offered = Channel.CreateBounded<ScreenInvitation>(2);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? screen = null;
        Task Open(ScreenInvitation invitation) =>
            client.MirrorScreenAsync(_ => Assert.Fail(), stop.Token, invitation: invitation);

        var listening = client.ListenForScreenAsync((invitation, withdrawn) =>
        {
            // 第一次在窗口确认回调中提前领取。第二次直接确认，由窗口稍后领取。
            if (!confirmation.Task.IsCompleted) screen = Open(invitation);
            offered.Writer.TryWrite(invitation);
            return confirmation.Task.WaitAsync(withdrawn);
        }, stop.Token);
        try
        {
            const uint full = 0x123456;
            await using var media = await PreparePhoneCastAsync(link, pc, phone, full, token);
            await media.SendAsync(Convert.FromHexString(DesktopRequest), token);
            var invitation = await offered.Reader.ReadAsync(token);
            Assert.IsFalse(invitation.IsConnectionRequest);
            // 先领取、尚未确认。用握手应答验证读循环仍在工作，且没有提前发成功回执或 OPEN。
            await ExpectScreenStandbyAsync(media, token);
            Assert.IsNotNull(screen);
            Assert.IsFalse(screen.IsCompleted);
            confirmation.SetResult(true);
            await ExpectOpenAndCloseAsync(media, full, screen);

            // 原通道已关闭，过期邀请不能回落到主动建链。下一次入站 SYNC 也能检出多发的逻辑帧。
            await Assert.ThrowsAsync<ScreenConnectionException>(() =>
                Open(invitation).WaitAsync(TimeSpan.FromSeconds(2), token));
            await using var next = await PreparePhoneCastAsync(link, pc, phone, full + 1, token);
            await next.SendAsync(Convert.FromHexString(DesktopRequest), token);
            var replacement = await offered.Reader.ReadAsync(token);
            Assert.AreNotSame(invitation, replacement);
            // 新通道复用相同的 session=99。原邀请不能冒领，也不能消耗新邀请。
            await Assert.ThrowsAsync<ScreenConnectionException>(() =>
                Open(invitation).WaitAsync(TimeSpan.FromSeconds(2), token));
            await ExpectScreenStandbyAsync(next, token);
            screen = Open(replacement);
            await ExpectOpenAndCloseAsync(next, full + 1, screen);
            Assert.IsFalse(client.Disconnected.IsCancellationRequested);
        }
        finally
        {
            await StopScreenListenerAsync(stop, listening, token);
            if (screen != null) await screen.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task ExpectOpenAndCloseAsync(XiaomiMediaClient media, uint full, Task opened)
        {
            Assert.AreEqual("1206000000086310112001", await ReadScreenFrameAsync(media, token));
            Assert.AreEqual("0C0400000008631804", await ReadScreenFrameAsync(media, token));
            // 配置 7 在分配视频端口前结束本次请求。
            await media.SendAsync(Convert.FromHexString("050400000008631807"), token, waitForAck: false);
            await Assert.ThrowsAsync<ScreenLimitException>(() => opened.WaitAsync(token));
            var closed = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(full, closed.Full);
            Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task IncomingScreenDeclinesOnceAndSkipsApplicationAndDuplicateRequests(bool claimInCallback,
        bool omittedSession)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = CreateCameraPhone(issuer, pc.Uid);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token);
        await using var client = await connecting;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var prompts = 0;
        var offered = Channel.CreateBounded<ScreenInvitation>(2);
        Task? screen = null;
        var listening = client.ListenForScreenAsync((invitation, _) =>
        {
            Interlocked.Increment(ref prompts);
            if (claimInCallback) screen = client.MirrorScreenAsync(_ => Assert.Fail(), stop.Token, invitation: invitation);
            offered.Writer.TryWrite(invitation);
            return Task.FromResult(false);
        }, stop.Token);
        try
        {
            await using var media = await PreparePhoneCastAsync(link, pc, phone, 0x123456, token);
            const string application = "1206000000086210102001";
            var request = omittedSession ? "120400000010102002" : DesktopRequest;
            var decline = omittedSession ? "1206000000080010112000" : "1206000000086310112000";
            await media.SendAsync(Convert.FromHexString(application + request + request), token);
            Assert.AreEqual(decline, await ReadScreenFrameAsync(media, token));
            var declined = await offered.Reader.ReadAsync(token);
            Assert.IsFalse(declined.IsConnectionRequest);
            var rejected = screen ?? client.MirrorScreenAsync(_ => Assert.Fail(), stop.Token, invitation: declined);
            await Assert.ThrowsAsync<ScreenConnectionException>(() => rejected.WaitAsync(TimeSpan.FromSeconds(2), token));
            await media.SendAsync(Convert.FromHexString(omittedSession ? "1206000000080010102002" : request), token);
            await ExpectScreenStandbyAsync(media, token);
            Assert.AreEqual(1, Volatile.Read(ref prompts));
            if (omittedSession)
            {
                // 同一备用通道可以再次收到没有会话号的新邀请。
                await Task.Delay(TimeSpan.FromMilliseconds(3100), token);
                await media.SendAsync(Convert.FromHexString(request), token);
                Assert.AreEqual(decline, await ReadScreenFrameAsync(media, token));
                Assert.AreNotSame(declined, await offered.Reader.ReadAsync(token));
                Assert.AreEqual(2, Volatile.Read(ref prompts));
            }
        }
        finally { await StopScreenListenerAsync(stop, listening, token); }
    }

    private static async Task ExpectScreenStandbyAsync(XiaomiMediaClient media, CancellationToken token)
    {
        await media.SendAsync(Convert.FromHexString("01050000001801220178"), token);
        StringAssert.StartsWith(await ReadScreenFrameAsync(media, token), "01");
    }

    private static async Task<string> ReadScreenFrameAsync(XiaomiMediaClient media, CancellationToken token)
    {
        while (true)
        {
            var frame = await media.ReceiveAsync(token);
            if (frame is not [0, 0, 0, 0, 0]) return Convert.ToHexString(frame);
        }
    }

    private static async Task StopScreenListenerAsync(CancellationTokenSource stop, Task listening, CancellationToken token)
    {
        await stop.CancelAsync();
        try { await listening.WaitAsync(token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
    }
}
