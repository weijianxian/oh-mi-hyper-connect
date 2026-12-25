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

    private sealed record Screen(Action<ReadOnlyMemory<byte>> Display, CancellationToken Token, bool Exclusive);

    private sealed class FakeDevice : IDeviceTransport, ITextClipboard
    {
        private int _activeScreens;
        public Exception? ScreenError { get; set; }
        public Channel<Screen> Screens { get; } = Channel.CreateUnbounded<Screen>();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<Screen> NextScreenAsync() => Screens.Reader.ReadAsync().AsTask().WaitAsync(Limit);

        public async Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
            CancellationToken cancellationToken)
        {
            if (ScreenError != null) throw ScreenError;
            var exclusive = Interlocked.Increment(ref _activeScreens) == 1;
            Screens.Writer.TryWrite(new Screen(display, cancellationToken, exclusive));
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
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
