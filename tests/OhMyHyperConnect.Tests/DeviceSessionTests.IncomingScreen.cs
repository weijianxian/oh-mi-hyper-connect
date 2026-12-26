using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

public sealed partial class DeviceSessionTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InvitationCanBeClaimedOnceBeforeOrAfterConfirmationReturns(bool openInCallback)
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        await using var other = new DeviceSession(Phone, peer, peer);
        var invitation = new ScreenInvitation();
        var frames = 0;
        var prompts = 0;
        Func<bool> needsKeyFrame = () => true;
        Task<string?>? screen = null;
        Task<string?> Open(ScreenInvitation request) =>
            session.StartScreenAsync(_ => frames++, needsKeyFrame, request);

        var listening = session.ListenForScreenAsync((request, _) =>
        {
            prompts++;
            if (openInCallback) screen = Open(request);
            return Task.FromResult(true);
        });
        Assert.AreSame(listening, session.ListenForScreenAsync((_, _) => Task.FromResult(false)));
        var listener = await peer.NextListenerAsync();
        Assert.AreSame(Phone, listener.Device);
        Assert.IsTrue(await listener.Offer(invitation, default).WaitAsync(Limit));
        Assert.IsNotNull(await other.StartScreenAsync(_ => { }, invitation: invitation).WaitAsync(Limit));
        Assert.IsNotNull(await Open(new ScreenInvitation()).WaitAsync(Limit));
        screen ??= Open(invitation);
        var active = await peer.NextScreenAsync();
        Assert.AreSame(invitation, peer.Claimed);
        Assert.AreSame(needsKeyFrame, peer.NeedsKeyFrame);
        Assert.IsNotNull(await Open(invitation).WaitAsync(Limit));
        Assert.IsFalse(await listener.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        Assert.AreEqual(1, prompts);
        Assert.IsFalse(active.Token.IsCancellationRequested);
        Assert.IsNotNull(await session.StartCameraAsync(new Progress<CameraProgress>(), (_, _) => { }).WaitAsync(Limit));

        active.Display(ReadOnlyMemory<byte>.Empty);
        Assert.AreEqual(1, frames);
        var key = new ScreenInput.Key(ScreenKey.Home);
        Assert.IsTrue(session.TrySendScreenInput(key));
        Assert.IsTrue(active.Input.TryRead(out var received));
        Assert.AreEqual(key, received);
        session.StopScreen();
        Assert.IsNull(await screen.WaitAsync(Limit));
        Assert.IsNotNull(await Open(invitation).WaitAsync(Limit));
        Assert.IsFalse(peer.Screens.Reader.TryPeek(out _));
        Assert.IsFalse(listening.IsCompleted);
    }

    [TestMethod]
    public async Task IncomingScreenDoesNotInterruptCameraOrManualScreenAndNeverFallsBack()
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        var prompts = 0;
        var listening = session.ListenForScreenAsync((_, _) =>
        {
            prompts++;
            return Task.FromResult(true);
        });
        var listener = await peer.NextListenerAsync();
        var invitation = new ScreenInvitation();
        Assert.IsTrue(await listener.Offer(invitation, default).WaitAsync(Limit));
        var camera = session.StartCameraAsync(new Progress<CameraProgress>(), (_, _) => { });
        Assert.IsFalse(await listener.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        session.StopCamera();
        Assert.IsNull(await camera.WaitAsync(Limit));
        Assert.IsNotNull(await session.StartScreenAsync(_ => { }, invitation: invitation).WaitAsync(Limit));

        var manual = session.StartScreenAsync(_ => { });
        var active = await peer.NextScreenAsync();
        Assert.IsFalse(await listener.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        Assert.IsNotNull(await session.StartScreenAsync(_ => { }, invitation: invitation).WaitAsync(Limit));
        Assert.AreSame(manual, session.StartScreenAsync(_ => { }));
        Assert.IsFalse(active.Token.IsCancellationRequested);
        Assert.AreEqual(1, prompts);
        Assert.IsNull(peer.Claimed);
        session.StopScreen();
        Assert.IsNull(await manual.WaitAsync(Limit));
        await session.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.IsTrue(listening.IsCompletedSuccessfully);

        var unsupported = new FakeDevice();
        await using var legacy = new DeviceSession(Phone, unsupported, unsupported);
        await legacy.ListenForScreenAsync((_, _) => Task.FromResult(true)).WaitAsync(Limit);
        Assert.IsNotNull(await legacy.StartScreenAsync(_ => { }, invitation: invitation).WaitAsync(Limit));
        Assert.IsFalse(unsupported.Screens.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task ManualScreenDismissesPendingInvitationAndLateApprovalCannotReplaceIt()
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = session.ListenForScreenAsync((_, token) =>
        {
            entered.SetResult(token);
            return decision.Task.WaitAsync(Limit);
        });
        var listener = await peer.NextListenerAsync();
        var invitation = new ScreenInvitation();
        var offered = listener.Offer(invitation, default);
        var prompt = await entered.Task.WaitAsync(Limit);
        var manual = session.StartScreenAsync(_ => { });
        var active = await peer.NextScreenAsync();
        Assert.IsTrue(prompt.IsCancellationRequested);
        decision.SetResult(true);
        Assert.IsFalse(await offered.WaitAsync(Limit));
        Assert.IsFalse(active.Token.IsCancellationRequested);
        Assert.IsFalse(listening.IsCompleted);
        session.StopScreen();
        Assert.IsNull(await manual.WaitAsync(Limit));
        Assert.IsNotNull(await session.StartScreenAsync(_ => { }, invitation: invitation).WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WithdrawnOrDeclinedPromptCancelsOnlyItsTentativeScreen(bool withdraw)
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        using var withdrawn = new CancellationTokenSource();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>? screen = null;
        var listening = session.ListenForScreenAsync((invitation, _) =>
        {
            screen = session.StartScreenAsync(_ => { }, invitation: invitation);
            return decision.Task.WaitAsync(Limit);
        });
        var listener = await peer.NextListenerAsync();
        var offered = listener.Offer(new ScreenInvitation(), withdrawn.Token);
        var active = await peer.NextScreenAsync();
        Assert.IsFalse(offered.IsCompleted);
        if (withdraw) await withdrawn.CancelAsync();
        decision.SetResult(withdraw);
        Assert.IsFalse(await offered.WaitAsync(Limit));
        Assert.IsTrue(active.Token.IsCancellationRequested);
        Assert.IsNull(await screen!.WaitAsync(Limit));
        Assert.IsFalse(listening.IsCompleted);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ListenerRetriesDisconnectAndFailureButRetiresOldOffersAndStopsOnPermanentErrors(bool identityChanged)
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer)
        {
            InitialScreenRetryDelay = TimeSpan.FromMilliseconds(10)
        };
        var listening = session.ListenForScreenAsync((_, _) => Task.FromResult(true));
        var first = await peer.NextListenerAsync();
        var old = new ScreenInvitation();
        Assert.IsTrue(await first.Offer(old, default).WaitAsync(Limit));
        first.Finish.SetResult();
        var second = await peer.NextListenerAsync();
        Assert.IsTrue(first.Token.IsCancellationRequested);
        Assert.IsFalse(await first.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        Assert.IsNotNull(await session.StartScreenAsync(_ => { }, invitation: old).WaitAsync(Limit));
        second.Finish.SetException(new IOException());
        var third = await peer.NextListenerAsync();
        Assert.IsTrue(second.Token.IsCancellationRequested);
        Assert.IsTrue(await third.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        third.Finish.SetException(identityChanged ? new TransferDeviceUnavailableException() : new NotSupportedException());
        await listening.WaitAsync(Limit);
        Assert.IsFalse(await third.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        Assert.IsFalse(peer.Screens.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task DisconnectCancelsPromptAndWaitsForItsCleanup()
    {
        var peer = new IncomingScreenDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = session.ListenForScreenAsync((_, token) =>
        {
            entered.SetResult(token);
            return release.Task.WaitAsync(Limit);
        });
        var listener = await peer.NextListenerAsync();
        var offered = listener.Offer(new ScreenInvitation(), default);
        var prompt = await entered.Task.WaitAsync(Limit);
        Assert.IsFalse(await listener.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = prompt.Register(cancelled.SetResult);
        var offline = session.DisposeAsync().AsTask();
        var signOut = session.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(Limit);
        Assert.IsFalse(offline.IsCompleted);
        Assert.IsFalse(signOut.IsCompleted);
        release.SetResult(true);
        Assert.IsFalse(await offered.WaitAsync(Limit));
        await Task.WhenAll(offline, signOut, listening).WaitAsync(Limit);
        Assert.IsFalse(await listener.Offer(new ScreenInvitation(), default).WaitAsync(Limit));
        Assert.Throws<ObjectDisposedException>(() => { _ = session.ListenForScreenAsync((_, _) => Task.FromResult(true)); });
    }

    private sealed record ScreenListener(TransferDevice Device, Func<ScreenInvitation, CancellationToken, Task<bool>> Offer,
        CancellationToken Token)
    {
        internal TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class IncomingScreenDevice : FakeDevice, IIncomingScreenTransport, IDeviceCameraTransport
    {
        private readonly Channel<ScreenListener> _listeners = Channel.CreateUnbounded<ScreenListener>();
        internal ScreenInvitation? Claimed { get; private set; }
        internal Func<bool>? NeedsKeyFrame { get; private set; }

        internal IncomingScreenDevice() => Release.SetResult();
        internal Task<ScreenListener> NextListenerAsync() => _listeners.Reader.ReadAsync().AsTask().WaitAsync(Limit);

        public Task ListenForScreenAsync(TransferDevice device, Func<ScreenInvitation, CancellationToken, Task<bool>> offer,
            CancellationToken cancellationToken)
        {
            var listener = new ScreenListener(device, offer, cancellationToken);
            _listeners.Writer.TryWrite(listener);
            return listener.Finish.Task.WaitAsync(cancellationToken);
        }

        public Task MirrorScreenAsync(TransferDevice device, ScreenInvitation invitation, Action<ReadOnlyMemory<byte>> display,
            CancellationToken cancellationToken, ChannelReader<ScreenInput> input, Func<bool>? needsKeyFrame)
        {
            Claimed = invitation;
            NeedsKeyFrame = needsKeyFrame;
            return base.MirrorScreenAsync(device, display, cancellationToken, input);
        }

        public Task PreviewCameraAsync(TransferDevice device, ChannelReader<CameraLens> switches,
            IProgress<CameraProgress> progress, Action<CameraLens, CameraFrame> display,
            CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
