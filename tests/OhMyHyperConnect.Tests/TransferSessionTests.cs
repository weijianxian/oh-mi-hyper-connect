using System.Diagnostics;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class TransferSessionTests
{
    private const string Destination = @"C:\fake\接收目录";
    private static readonly TransferDevice Phone = new("opaque/ID:1", "手机 2");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task DiscoveryCoalescesRefreshAndKeepsOneListenerPerOpaqueId()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var sameName = new TransferDevice("opaque/id:1", Phone.Name);
        var other = new TransferDevice("other", "手机 10");
        session.Start();
        session.Start();
        var first = await NextAsync(transport.Scans);
        session.Refresh();
        session.Refresh();
        Assert.IsFalse(transport.Scans.Reader.TryPeek(out _));
        first.SetResult([other, Phone, sameName, Phone]);
        var second = await NextAsync(transport.Scans);
        Assert.IsEmpty(session.Devices);

        var listeners = new Dictionary<string, Incoming>();
        for (int i = 0; i < 3; i++)
        {
            var call = await NextAsync(transport.Receives);
            listeners.Add(call.Device.Id, call);
        }
        var verified = Phone with { Id = "bound-to-certificate" };
        listeners[Phone.Id].Authenticate(verified);
        listeners[other.Id].Connected();
        CollectionAssert.AreEqual(new[] { verified, other }, session.Devices.ToArray());
        Assert.DoesNotContain(sameName, session.Devices);
        second.SetException(new IOException("private-token"));
        await UntilAsync(session, () => session.DiscoveryError != null);
        Assert.IsFalse(session.DiscoveryError!.Contains("private-token"));
        Assert.HasCount(2, session.Devices);
        Assert.IsFalse(transport.Scans.Reader.TryPeek(out _));

        var renamed = other with { Name = "平板" };
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([renamed]);
        await UntilAsync(session, () => session.DiscoveryError == null);
        Assert.HasCount(2, session.Devices);
        Assert.Contains(other, session.Devices);
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([renamed]);
        await UntilAsync(session, () => session.Devices.Count == 2 && listeners[sameName.Id].Token.IsCancellationRequested);
        Assert.Contains(verified, session.Devices);
        Assert.IsFalse(listeners[Phone.Id].Token.IsCancellationRequested);
        Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));

        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Phone, sameName, other]);
        var replacement = await NextAsync(transport.Receives);
        Assert.AreEqual(sameName, replacement.Device);
        Assert.IsFalse(replacement.Token.IsCancellationRequested);
    }

    [TestMethod]
    public async Task OneOnlineDeviceDoesNotHideAnotherPendingAuthentication()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        session.Start();
        var scan = await NextAsync(transport.Scans);
        Assert.IsTrue(session.IsAuthenticating);
        scan.SetResult([Phone, new("tablet", "平板")]);
        var first = await NextAsync(transport.Receives);
        var second = await NextAsync(transport.Receives);
        first.Connected();
        Assert.AreEqual(first.Device, session.Devices.Single());
        Assert.IsTrue(session.IsAuthenticating);
        second.Connected();
        await UntilAsync(session, () => !session.IsAuthenticating);
        Assert.HasCount(2, session.Devices);
    }

    [TestMethod]
    public async Task InterruptedReceiveRequiresReauthenticationBeforeTheDeviceIsAvailableAgain()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept)
        {
            InitialRetryDelay = TimeSpan.FromMinutes(1)
        };
        var call = await ListenAsync(session, transport);
        call.Connected();
        Assert.IsTrue(await call.Confirm([new("file", 10)]));
        call.Reply.SetException(new EndOfStreamException());
        await UntilAsync(session, () => session.Devices.Count == 0 && !session.IsAuthenticating);
        Assert.AreEqual(TransferPhase.Failed, session.Transfers.Single().Progress.Phase);

        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Phone]);
        var retry = await NextAsync(transport.Receives);
        Assert.IsEmpty(session.Devices);
        Assert.IsTrue(session.IsAuthenticating);
        retry.Connected();
        Assert.AreEqual(Phone, session.Devices.Single());
    }

    [TestMethod]
    public async Task DiscoveryRunsPeriodicallyAndBacksOffAfterFailedConnection()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept)
        {
            DiscoveryInterval = TimeSpan.FromMilliseconds(50),
            InitialRetryDelay = TimeSpan.FromMilliseconds(200)
        };
        var first = await ListenAsync(session, transport);
        var watch = Stopwatch.StartNew();
        first.Reply.SetException(new IOException("private-token"));
        (await NextAsync(transport.Scans)).SetResult([Phone]);
        var retry = await NextAsync(transport.Receives);
        Assert.IsTrue(watch.Elapsed >= TimeSpan.FromMilliseconds(150));
        Assert.AreEqual(Phone, retry.Device);
        StringAssert.Contains(session.DiscoveryError, "小米账号");
        Assert.IsFalse(session.DiscoveryError!.Contains("private-token"));
        watch.Restart();
        retry.Reply.SetException(new TimeoutException());
        var recovered = await NextAsync(transport.Receives);
        Assert.IsTrue(watch.Elapsed >= TimeSpan.FromMilliseconds(350));
        recovered.Connected();
        Assert.IsNull(session.DiscoveryError);
        Assert.IsEmpty(session.Transfers);
    }

    [TestMethod]
    public async Task ManualRefreshRetriesOnlyFailedListenersAndKeepsWorkingDeviceAvailable()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept)
        {
            InitialRetryDelay = TimeSpan.FromMinutes(1)
        };
        var tablet = new TransferDevice("other", "平板");
        session.Start();
        (await NextAsync(transport.Scans)).SetResult([Phone, tablet]);
        var failing = await NextAsync(transport.Receives);
        var working = await NextAsync(transport.Receives);
        failing.Reply.SetException(new UnauthorizedAccessException("private-token"));
        await UntilAsync(session, () => session.DiscoveryError != null);
        working.Connected();
        Assert.IsNull(session.DiscoveryError);
        Assert.AreEqual(working.Device, session.Devices.Single());

        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Phone, tablet]);
        var retry = await NextAsync(transport.Receives);
        Assert.AreEqual(failing.Device, retry.Device);
        Assert.IsFalse(working.Token.IsCancellationRequested);
        Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));
        Assert.IsNull(session.DiscoveryError);
    }

    [TestMethod]
    public async Task SendWaitsForReceiptAndIgnoresLateProgress()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        string[] paths = [@"C:\fake\a.txt", @"C:\fake\b.txt"];
        var sending = session.SendAsync(Phone, paths);
        paths[0] = "changed";
        var call = await NextAsync(transport.Sends);
        Assert.AreEqual(@"C:\fake\a.txt", call.Paths[0]);
        var before = session.Transfers.Single();
        Assert.AreEqual("a.txt", before.Files[0].Name);
        Assert.AreEqual(TransferDirection.Send, before.Direction);
        call.Report(new(TransferPhase.WaitingForConfirmation, 0, 10));
        call.Report(new(TransferPhase.Transferring, 10, 10));
        call.Report(new(TransferPhase.Verifying, 10, 10));
        call.Report(new(TransferPhase.Transferring, 5, 10));
        call.Report(new(TransferPhase.Completed, 10, 10));
        Assert.AreEqual(TransferPhase.Verifying, session.Transfers.Single().Progress.Phase);
        Assert.AreEqual(TransferPhase.Preparing, before.Progress.Phase);
        Assert.IsFalse(sending.IsCompleted);
        call.Reply.SetResult();
        var result = await sending.WaitAsync(Limit);
        Assert.AreEqual(TransferPhase.Completed, result.Progress.Phase);
        Assert.AreEqual(before.Id, result.Id);
        session.Cancel(result.Id);
        call.Report(new(TransferPhase.Verifying, 10, 10));
        Assert.AreSame(result, session.Transfers.Single());
    }

    [TestMethod]
    public async Task CancellationTargetsOnlyOneSendAndHonorsCallerToken()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        using var caller = new CancellationTokenSource();
        var first = session.SendAsync(Phone, ["one"]);
        var firstCall = await NextAsync(transport.Sends);
        var id = session.Transfers.Single().Id;
        var second = session.SendAsync(Phone, ["two"], caller.Token);
        var secondCall = await NextAsync(transport.Sends);
        session.Cancel(Guid.NewGuid());
        session.Cancel(id);
        session.Cancel(id);
        Assert.AreEqual(TransferPhase.Cancelled, (await first.WaitAsync(Limit)).Progress.Phase);
        Assert.IsTrue(firstCall.Token.IsCancellationRequested);
        Assert.IsFalse(secondCall.Token.IsCancellationRequested);
        caller.Cancel();
        var result = await second.WaitAsync(Limit);
        Assert.AreNotEqual(id, result.Id);
        Assert.AreEqual(TransferPhase.Cancelled, result.Progress.Phase);
        var preCancelled = await session.SendAsync(Phone, ["three"], caller.Token).WaitAsync(Limit);
        Assert.AreEqual(TransferPhase.Cancelled, preCancelled.Progress.Phase);
        Assert.IsFalse(transport.Sends.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task SendDistinguishesRejectionRemoteCancellationAndSanitizedFailures()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        async Task<TransferSnapshot> FailAsync(Exception error)
        {
            var task = session.SendAsync(Phone, ["file"]);
            (await NextAsync(transport.Sends)).Reply.SetException(error);
            return await task.WaitAsync(Limit);
        }

        Assert.AreEqual(TransferPhase.Declined, (await FailAsync(new TransferDeclinedException())).Progress.Phase);
        Assert.AreEqual(TransferPhase.Cancelled, (await FailAsync(new RemoteCancelledException())).Progress.Phase);
        var timeout = await FailAsync(new OperationCanceledException());
        Assert.AreEqual(TransferPhase.Failed, timeout.Progress.Phase);
        StringAssert.Contains(timeout.Error, "超时");
        var failed = await FailAsync(new IOException("private-token"));
        Assert.AreEqual(TransferPhase.Failed, failed.Progress.Phase);
        Assert.IsFalse(failed.Error!.Contains("private-token"));
        Assert.IsFalse(transport.Sends.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task ReceivePublishesOfferBeforeAcceptingAndRelistensAfterDeclineAndSuccess()
    {
        var transport = new FakeTransport();
        var offers = new List<TransferSnapshot>();
        await using var session = new TransferSession(transport, Destination, (offer, _) =>
        {
            offers.Add(offer);
            return Task.FromResult(offers.Count > 1);
        });
        var first = await ListenAsync(session, transport);
        first.Connected();
        Assert.IsEmpty(session.Transfers);
        Assert.IsFalse(await first.Confirm([new("拒收.txt", 1)]));
        first.Reply.SetException(new TransferDeclinedException());
        var second = await NextAsync(transport.Receives);
        var declined = session.Transfers.Single();
        Assert.AreEqual(TransferPhase.Declined, declined.Progress.Phase);
        session.Cancel(declined.Id);
        first.Report(new(TransferPhase.Transferring, 1, 1));
        second.Connected();
        TransferFile[] files = [new("empty", 0), new("data", 17)];
        Assert.IsTrue(await second.Confirm(files));
        files[0] = new TransferFile("changed", 1);
        var offer = offers[1];
        Assert.AreEqual(TransferPhase.WaitingForConfirmation, offer.Progress.Phase);
        Assert.AreEqual(TransferDirection.Receive, offer.Direction);
        Assert.AreEqual(Phone, offer.Device);
        Assert.AreEqual(Destination, second.Destination);
        Assert.AreEqual(Destination, offer.Destination);
        Assert.AreEqual("empty", offer.Files[0].Name);
        Assert.AreEqual(17L, offer.Progress.TotalBytes);
        Assert.AreNotEqual(declined.Id, offer.Id);
        second.Report(new(TransferPhase.Verifying, 17, 17));
        Assert.IsFalse(session.Transfers.Single(item => item.Id == offer.Id).IsFinished);
        second.Reply.SetResult(["empty", "data"]);
        await NextAsync(transport.Receives);
        Assert.AreEqual(TransferPhase.Completed, session.Transfers.Single(item => item.Id == offer.Id).Progress.Phase);
        Assert.AreSame(declined, session.Transfers.Single(item => item.Id == declined.Id));
    }

    [TestMethod]
    [DataRow("remote")]
    [DataRow("error")]
    [DataRow("ended")]
    public async Task ReceiveEndingDuringConfirmationCancelsDialogAndDiscardsLateAnswer(string ending)
    {
        var transport = new FakeTransport();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken dialog = default;
        await using var session = new TransferSession(transport, Destination, (_, token) =>
        {
            dialog = token;
            return answer.Task;
        })
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(50)
        };
        var first = await ListenAsync(session, transport);
        first.Connected();
        var decision = first.Confirm([new("first", 8)]);
        var id = session.Transfers.Single().Id;
        Assert.IsFalse(dialog.IsCancellationRequested);
        if (ending == "remote") first.Reply.SetException(new RemoteCancelledException());
        else if (ending == "error") first.Reply.SetException(new IOException("private-token"));
        else first.Reply.SetResult([]);

        await UntilAsync(session, () => session.Transfers.Single().IsFinished);
        var finished = session.Transfers.Single();
        Assert.IsTrue(dialog.IsCancellationRequested);
        Assert.AreEqual(ending == "remote" ? TransferPhase.Cancelled : TransferPhase.Failed, finished.Progress.Phase);
        var next = await NextAsync(transport.Receives);
        next.Connected();
        var newDecision = next.Confirm([new("next", 0)]);
        Assert.IsFalse(dialog.IsCancellationRequested);
        answer.SetResult(true);
        Assert.IsFalse(await decision.WaitAsync(Limit));
        Assert.IsTrue(await newDecision.WaitAsync(Limit));
        first.Report(new(TransferPhase.Transferring, 8, 8));
        Assert.AreSame(finished, session.Transfers.Single(item => item.Id == id));
        Assert.AreEqual(TransferPhase.Transferring, session.Transfers.Single(item => item.Id != id).Progress.Phase);
    }

    [TestMethod]
    public async Task CancellingAnOfferReopensOnlyItsListenerAndLeavesSendRunning()
    {
        var transport = new FakeTransport();
        var dialog = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new TransferSession(transport, Destination, (_, _) => dialog.Task);
        var incoming = await ListenAsync(session, transport);
        incoming.Connected();
        var decision = incoming.Confirm([new("incoming", 12)]);
        var offer = session.Transfers.Single();
        var sending = session.SendAsync(Phone, ["outgoing"]);
        var outgoing = await NextAsync(transport.Sends);

        session.Cancel(offer.Id);
        session.Cancel(offer.Id);
        var replacement = await NextAsync(transport.Receives);
        dialog.SetResult(true);
        Assert.IsFalse(await decision.WaitAsync(Limit));
        Assert.IsFalse(await incoming.Confirm([new("late", 1)]));
        Assert.AreEqual(TransferPhase.Cancelled, session.Transfers.Single(item => item.Id == offer.Id).Progress.Phase);
        Assert.IsFalse(replacement.Token.IsCancellationRequested);
        Assert.IsFalse(outgoing.Token.IsCancellationRequested);
        outgoing.Reply.SetResult();
        Assert.AreEqual(TransferPhase.Completed, (await sending.WaitAsync(Limit)).Progress.Phase);
        Assert.HasCount(2, session.Transfers);
    }

    [TestMethod]
    public async Task ConfirmationDeadlineReturnsFalseAndPreservesTimeoutAfterProtocolDecline()
    {
        var transport = new FakeTransport();
        CancellationToken dialog = default;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new TransferSession(transport, Destination, (_, token) =>
        {
            dialog = token;
            return answer.Task;
        })
        {
            ConfirmationTimeout = TimeSpan.FromMilliseconds(80),
            InitialRetryDelay = TimeSpan.FromMilliseconds(50)
        };
        var call = await ListenAsync(session, transport);
        call.Connected();
        Assert.IsFalse(await call.Confirm([new("file", 3)]).WaitAsync(Limit));
        Assert.IsTrue(dialog.IsCancellationRequested);
        call.Reply.SetException(new TransferDeclinedException());
        answer.SetResult(true);
        await NextAsync(transport.Receives);
        var result = session.Transfers.Single();
        Assert.AreEqual(TransferPhase.Failed, result.Progress.Phase);
        StringAssert.Contains(result.Error, "超时");
    }

    [TestMethod]
    public async Task DisposeWaitsForBothDirectionsAndAllowsNewSession()
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport { Drain = drain.Task };
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new TransferSession(transport, Destination, async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return true;
            }
            finally
            {
                close.TrySetResult();
            }
        });
        try
        {
            var receive = await ListenAsync(session, transport);
            receive.Connected();
            var decision = receive.Confirm([new("incoming", 1)]);
            var sending = session.SendAsync(Phone, ["outgoing"]);
            var send = await NextAsync(transport.Sends);
            var sendCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = send.Token.Register(() => sendCancelled.TrySetResult());
            var stopping = session.DisposeAsync().AsTask();
            var stoppingAgain = session.DisposeAsync().AsTask();
            await Task.WhenAll(close.Task, sendCancelled.Task).WaitAsync(Limit);
            Assert.IsFalse(await decision.WaitAsync(Limit));
            Assert.IsTrue(receive.Token.IsCancellationRequested);
            Assert.IsTrue(send.Token.IsCancellationRequested);
            Assert.IsFalse(stopping.IsCompleted);
            Assert.IsFalse(stoppingAgain.IsCompleted);
            drain.SetResult();
            await Task.WhenAll(stopping, stoppingAgain).WaitAsync(Limit);
            Assert.AreEqual(TransferPhase.Cancelled, (await sending).Progress.Phase);
            Assert.IsTrue(session.Transfers.All(item => item.Progress.Phase == TransferPhase.Cancelled));
            Assert.Throws<ObjectDisposedException>(session.Start);
        }
        finally
        {
            drain.TrySetResult();
            await session.DisposeAsync();
        }

        await using var replacement = new TransferSession(transport, "other", Accept);
        var fresh = await ListenAsync(replacement, transport);
        Assert.AreEqual("other", fresh.Destination);
        Assert.IsEmpty(replacement.Transfers);
    }

    private static Task<bool> Accept(TransferSnapshot _, CancellationToken token) => Task.FromResult(true);

    private static async Task<Incoming> ListenAsync(TransferSession session, FakeTransport transport)
    {
        session.Start();
        (await NextAsync(transport.Scans)).SetResult([Phone]);
        return await NextAsync(transport.Receives);
    }

    private static Task<T> NextAsync<T>(Channel<T> channel) => channel.Reader.ReadAsync().AsTask().WaitAsync(Limit);

    private static async Task UntilAsync(TransferSession session, Func<bool> ready)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (ready()) signal.TrySetResult();
        }
        session.Changed += Check;
        try
        {
            Check();
            await signal.Task.WaitAsync(Limit);
        }
        finally
        {
            session.Changed -= Check;
        }
    }

    private sealed record Outgoing(IReadOnlyList<string> Paths, Action<TransferProgress> Report, CancellationToken Token)
    {
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Incoming(TransferDevice Device, string Destination, Action<TransferDevice> Authenticate,
        Func<IReadOnlyList<TransferFile>, Task<bool>> Confirm, Action<TransferProgress> Report, CancellationToken Token)
    {
        public void Connected() => Authenticate(Device);
        public TaskCompletionSource<IReadOnlyList<string>> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeTransport : ITransferTransport
    {
        public Channel<TaskCompletionSource<IReadOnlyList<TransferDevice>>> Scans { get; } =
            Channel.CreateUnbounded<TaskCompletionSource<IReadOnlyList<TransferDevice>>>();
        public Channel<Outgoing> Sends { get; } = Channel.CreateUnbounded<Outgoing>();
        public Channel<Incoming> Receives { get; } = Channel.CreateUnbounded<Incoming>();
        public Task Drain { get; init; } = Task.CompletedTask;

        public Task<IReadOnlyList<TransferDevice>> DiscoverAsync(CancellationToken cancellationToken)
        {
            var scan = new TaskCompletionSource<IReadOnlyList<TransferDevice>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Scans.Writer.TryWrite(scan);
            return scan.Task.WaitAsync(cancellationToken);
        }

        public async Task SendAsync(TransferDevice device, IReadOnlyList<string> paths,
            Action<TransferProgress> report, CancellationToken cancellationToken)
        {
            var call = new Outgoing(paths, report, cancellationToken);
            Sends.Writer.TryWrite(call);
            try { await call.Reply.Task.WaitAsync(cancellationToken); }
            finally { await Drain; }
        }

        public async Task<IReadOnlyList<string>> ReceiveAsync(TransferDevice device, string destination,
            Action<TransferDevice> authenticated, Func<IReadOnlyList<TransferFile>, Task<bool>> confirm,
            Action<TransferProgress> report, CancellationToken cancellationToken)
        {
            var call = new Incoming(device, destination, authenticated, confirm, report, cancellationToken);
            Receives.Writer.TryWrite(call);
            try { return await call.Reply.Task.WaitAsync(cancellationToken); }
            finally { await Drain; }
        }
    }
}
