using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class DeviceSessionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly TransferDevice Phone = new("offline/phone", "测试手机");

    [TestMethod]
    public async Task ScreenShowsTheFailedStageWithoutExposingUnderlyingErrors()
    {
        const string hint = "连接手机投屏端口超时。";
        var error = new IOException("private-token");
        var peer = new FakeDevice { ScreenError = new ScreenConnectionException(hint, error) };
        await using var session = new DeviceSession(Phone, peer, peer);
        Assert.AreEqual(hint, await session.StartScreenAsync(_ => Assert.Fail()).WaitAsync(Limit));
        peer.ScreenError = error;
        var fallback = await session.StartScreenAsync(_ => Assert.Fail()).WaitAsync(Limit);
        Assert.IsNotNull(fallback);
        Assert.IsFalse(fallback.Contains(error.Message));
    }

    [TestMethod]
    public async Task RestartWaitsForTeardownAndDropsLateFrames()
    {
        var peer = new FakeDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        var frames = 0;
        var first = session.StartScreenAsync(_ => Assert.Fail("停止后仍交付了旧画面。"));
        var old = await peer.NextScreenAsync();
        session.StopScreen();
        session.StopScreen();
        var restart = session.StartScreenAsync(_ => frames++);
        Assert.AreNotSame(first, restart);
        Assert.IsFalse(restart.IsCompleted);
        Assert.AreSame(restart, session.StartScreenAsync(_ => Assert.Fail()));
        Assert.IsTrue(old.Token.IsCancellationRequested);
        old.Display(ReadOnlyMemory<byte>.Empty);

        peer.Release.SetResult();
        Assert.IsNull(await first.WaitAsync(Limit));
        var current = await peer.NextScreenAsync();
        Assert.IsTrue(current.Exclusive);
        Assert.IsFalse(current.Token.IsCancellationRequested);
        current.Display(ReadOnlyMemory<byte>.Empty);
        Assert.AreEqual(1, frames);
        session.StopScreen();
        Assert.IsNull(await restart.WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OfflineAndSignOutBothWaitForCleanup(bool restartPending)
    {
        var peer = new FakeDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = session.StartClipboardAsync(ready.SetResult);
        await ready.Task.WaitAsync(Limit);
        Assert.IsTrue(peer.Listening);
        var screen = session.StartScreenAsync(_ => Assert.Fail());
        var active = await peer.NextScreenAsync();
        if (restartPending)
        {
            session.StopScreen();
            screen = session.StartScreenAsync(_ => Assert.Fail());
        }

        var offline = session.DisposeAsync().AsTask();
        var signOut = session.DisposeAsync().AsTask();
        Assert.IsNull(await sync.WaitAsync(Limit));
        Assert.IsFalse(peer.Listening);
        Assert.IsTrue(active.Token.IsCancellationRequested);
        Assert.IsFalse(offline.IsCompleted);
        Assert.IsFalse(signOut.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => { _ = session.StartScreenAsync(_ => Assert.Fail()); });
        Assert.Throws<ObjectDisposedException>(() => { _ = session.StartClipboardAsync(ready.SetResult); });
        peer.Release.SetResult();
        await Task.WhenAll(offline, signOut).WaitAsync(Limit);
        Assert.IsNull(await screen);
        Assert.IsFalse(peer.Screens.Reader.TryPeek(out _));
        session.StopScreen();
        session.StopClipboard();
    }

    [TestMethod]
    public void ScreenPointsRespectLetterboxingCaptureAndRotation()
    {
        Assert.IsNull(ScreenPoint.Map(99, 200, 400, 400, 1080, 2160, false));
        Assert.IsNull(ScreenPoint.Map(300, 200, 400, 400, 1080, 2160, false));
        Assert.AreEqual(new ScreenPoint(540, 1080), ScreenPoint.Map(200, 200, 400, 400, 1080, 2160, false));
        Assert.AreEqual(new ScreenPoint(0, 2159), ScreenPoint.Map(-10, 500, 400, 400, 1080, 2160, true));
        Assert.IsNull(ScreenPoint.Map(200, 99, 400, 400, 2160, 1080, false));
        Assert.AreEqual(new ScreenPoint(2159, 1079), ScreenPoint.Map(399.99, 299.99, 400, 400, 2160, 1080, false));
        Assert.IsNull(ScreenPoint.Map(0, 0, 0, 400, 2160, 1080, true));
    }

    [TestMethod]
    public async Task InputOnlyReachesTheActiveStreamAndReservesSpaceForRelease()
    {
        var peer = new FakeDevice();
        peer.Release.SetResult();
        await using var session = new DeviceSession(Phone, peer, peer);
        var home = new ScreenInput.Key(ScreenKey.Home);
        var press = new ScreenInput.Pointer(ScreenPointerAction.Press, new(50, 50));
        var release = new ScreenInput.Pointer(ScreenPointerAction.Release, new(50, 50));
        var screen = session.StartScreenAsync(_ => { });
        var first = await peer.NextScreenAsync();
        Assert.IsFalse(session.TrySendScreenInput(home));
        first.Display(ReadOnlyMemory<byte>.Empty);
        Assert.IsTrue(session.TrySendScreenInput(press));
        for (var index = 0; index < 100; index++) session.TrySendScreenInput(home);
        Assert.IsFalse(session.TrySendScreenInput(home));
        Assert.IsTrue(session.TrySendScreenInput(release));
        Assert.IsTrue(first.Input.TryRead(out var command));
        Assert.AreEqual(press, command);
        session.StopScreen();
        Assert.IsFalse(session.TrySendScreenInput(home));
        Assert.IsNull(await screen.WaitAsync(Limit));

        var restart = session.StartScreenAsync(_ => { });
        var second = await peer.NextScreenAsync();
        first.Display(ReadOnlyMemory<byte>.Empty);
        Assert.IsFalse(session.TrySendScreenInput(home));
        second.Display(ReadOnlyMemory<byte>.Empty);
        Assert.IsFalse(second.Input.TryPeek(out _));
        Assert.IsFalse(session.TrySendScreenInput(new ScreenInput.Text("")));
        Assert.IsFalse(session.TrySendScreenInput(new ScreenInput.Text(new string('a', ScreenInput.Text.MaxLength + 1))));
        Assert.IsTrue(session.TrySendScreenInput(home));
        Assert.IsTrue(second.Input.TryRead(out command));
        Assert.AreEqual(home, command);
        session.StopScreen();
        Assert.IsNull(await restart.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task LateFirstFrameAfterRemoteCloseCannotReplaceNewInputQueue()
    {
        var peer = new FakeDevice();
        peer.Release.SetResult();
        await using var session = new DeviceSession(Phone, peer, peer);
        var first = session.StartScreenAsync(_ => Assert.Fail("旧流已结束。"));
        var old = await peer.NextScreenAsync();
        old.Finish.SetResult();
        Assert.IsNull(await first.WaitAsync(Limit));

        var second = session.StartScreenAsync(_ => { });
        var current = await peer.NextScreenAsync();
        current.Display(ReadOnlyMemory<byte>.Empty);
        old.Display(ReadOnlyMemory<byte>.Empty);
        var key = new ScreenInput.Key(ScreenKey.Back);
        Assert.IsTrue(session.TrySendScreenInput(key));
        Assert.IsTrue(current.Input.TryRead(out var command));
        Assert.AreEqual(key, command);
        current.Finish.SetResult();
        Assert.IsNull(await second.WaitAsync(Limit));
    }

    private sealed record Screen(Action<ReadOnlyMemory<byte>> Display, CancellationToken Token, bool Exclusive,
        ChannelReader<ScreenInput> Input)
    {
        internal TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeDevice : IDeviceTransport, ITextClipboard
    {
        private int _activeScreens;
        public Exception? ScreenError { get; set; }
        public Channel<Screen> Screens { get; } = Channel.CreateUnbounded<Screen>();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Screen> NextScreenAsync() => Screens.Reader.ReadAsync().AsTask().WaitAsync(Limit);

        public async Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
            CancellationToken cancellationToken, ChannelReader<ScreenInput>? input = null)
        {
            if (ScreenError != null) throw ScreenError;
            var exclusive = Interlocked.Increment(ref _activeScreens) == 1;
            var screen = new Screen(display, cancellationToken, exclusive, input!);
            Screens.Writer.TryWrite(screen);
            try { await screen.Finish.Task.WaitAsync(cancellationToken); }
            finally
            {
                await Release.Task.WaitAsync(Limit);
                Interlocked.Decrement(ref _activeScreens);
            }
        }

        public event Action<string>? TextCopied;
        public bool Listening => TextCopied != null;
        public Task SetTextAsync(string text, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SyncClipboardAsync(TransferDevice device, IAsyncEnumerable<string> outgoing,
            Func<string, CancellationToken, Task> received, Action ready, CancellationToken cancellationToken)
        {
            ready();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
