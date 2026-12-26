using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

public sealed partial class TransferSessionTests
{
    private static readonly DeviceReconnectHint SavedHint = new("192.168.1.20", 34567, "adapter-1",
        "192.168.1.10", 24, "192.168.1.1", DateTimeOffset.UtcNow.AddMinutes(-5));
    private static readonly TransferDevice Candidate = new($"{SavedHint.Address}:{SavedHint.Port}", "手机")
    {
        StableId = new string('A', 64), ReconnectHint = SavedHint
    };
    private static readonly TransferDevice Verified = Candidate with { Id = $"{Candidate.Id}/{Candidate.StableId}" };

    private static DeviceCacheSnapshot RememberedPhone(DeviceReconnectHint hint) =>
        new([new RememberedDevice(Candidate.StableId, Candidate.Name) { ReconnectHint = hint }], Candidate.StableId);

    private static async Task<Incoming> StartReconnectAsync(TransferSession session, FakeTransport transport)
    {
        session.UpdateReconnectDevices(RememberedPhone(SavedHint));
        session.Start();
        (await NextAsync(transport.Scans)).SetResult([Candidate]);
        return await NextAsync(transport.Receives);
    }

    [TestMethod]
    public async Task ReconnectRequiresAuthenticationAndSurvivesTwoEmptyDiscoveryRounds()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var known = RememberedPhone(SavedHint).Devices.Single();
        session.UpdateReconnectDevices(new([new("legacy", "旧设备"), known], known.StableId));
        session.Start();
        var scan = await NextAsync(transport.Scans);
        Assert.AreEqual(known, transport.Remembered.Single());
        Assert.IsEmpty(session.Devices);

        scan.SetResult([Candidate]);
        var listener = await NextAsync(transport.Receives);
        Assert.AreEqual(Candidate, listener.Device);
        Assert.AreEqual(SavedHint, listener.Device.ReconnectHint);
        Assert.IsTrue(session.IsAuthenticating);
        Assert.IsEmpty(session.Devices);
        Assert.IsNull(await listener.Confirm([new("early.txt", 1)]));
        Assert.IsEmpty(session.Transfers);

        listener.Authenticate(Verified);
        await UntilAsync(session, () => !session.IsAuthenticating);
        var online = session.Devices.Single();
        Assert.AreEqual(Verified, online);
        Assert.AreNotEqual(Guid.Empty, online.ConnectionGeneration);
        for (int round = 0; round < 2; round++)
        {
            session.Refresh();
            (await NextAsync(transport.Scans)).SetResult([]);
            await UntilAsync(session, () => !session.IsAuthenticating);
            Assert.IsTrue(online.IsSameConnection(session.Devices.Single()));
            Assert.IsFalse(listener.Token.IsCancellationRequested);
            Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));
        }
    }

    [TestMethod]
    public async Task WrongFullIdentityRejectsTheHintButAllowsANewBroadcast()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var listener = await StartReconnectAsync(session, transport);
        var otherId = Candidate.StableId[..8] + new string('B', 56);
        var other = Verified with { StableId = otherId, Id = $"{Candidate.Id}/{otherId}" };
        var error = Assert.ThrowsExactly<TransferDeviceUnavailableException>(() => listener.Authenticate(other));
        Assert.IsEmpty(session.Devices);
        Assert.IsNull(await listener.Confirm([new("wrong.txt", 1)]));
        // 替身的认证回调由测试线程触发，将异常送回正在等待的接收任务。
        listener.Reply.SetException(error);
        await UntilAsync(session, () => !session.IsAuthenticating);
        await AssertRejectedHintSkippedAsync(session, transport, SavedHint);

        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([new(Candidate.Id, Candidate.Name)]);
        var fresh = await NextAsync(transport.Receives);
        Assert.IsNull(fresh.Device.ReconnectHint);
        Assert.IsEmpty(session.Devices);
        fresh.Authenticate(Verified);
        Assert.AreEqual(Verified, session.Devices.Single());
    }

    [TestMethod]
    public async Task RejectedRelistenAlsoBlocksTheOlderVerificationTimeStillInTheCatalog()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var first = await StartReconnectAsync(session, transport);
        var renewed = SavedHint with { VerifiedAt = SavedHint.VerifiedAt.AddMinutes(1) };
        first.Authenticate(Verified with { ReconnectHint = renewed });
        Assert.AreEqual(Destination, await first.Confirm([new("received.txt", 1)]));
        first.Reply.SetResult(["received.txt"]);

        // 收件后监听器已使用新时间，目录仍持有旧时间。身份拒绝必须同时挡住两者。
        var next = await NextAsync(transport.Receives);
        Assert.AreEqual(renewed, next.Device.ReconnectHint);
        next.Reply.SetException(new TransferDeviceUnavailableException());
        await UntilAsync(session, () => session.Devices.Count == 0 && !session.IsAuthenticating);

        // 先让空扫描撤下退避中的监听器，再从旧快照重新发现同一端点。
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([]);
        await UntilAsync(session, () => !session.IsAuthenticating);
        await AssertRejectedHintSkippedAsync(session, transport, SavedHint);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TimestampUpdateKeepsIdentityRejectionUntilRouteChangeOrReaddition(bool forgetAndReadd)
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var listener = await StartReconnectAsync(session, transport);
        listener.Reply.SetException(new TransferDeviceUnavailableException());
        await UntilAsync(session, () => !session.IsAuthenticating);

        var updated = SavedHint with { VerifiedAt = SavedHint.VerifiedAt.AddMinutes(1) };
        session.UpdateReconnectDevices(RememberedPhone(updated));
        await AssertRejectedHintSkippedAsync(session, transport, updated);

        if (forgetAndReadd) session.UpdateReconnectDevices(new([], null));
        else updated = updated with { Gateway = "192.168.1.254" };
        session.UpdateReconnectDevices(RememberedPhone(updated));
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Candidate with { ReconnectHint = updated }]);
        var retry = await NextAsync(transport.Receives);
        Assert.AreEqual(Candidate, retry.Device);
        Assert.AreEqual(updated, retry.Device.ReconnectHint);
        Assert.IsEmpty(session.Devices);
        retry.Authenticate(Verified with { ReconnectHint = updated });
        Assert.AreEqual(updated, session.Devices.Single().ReconnectHint);
    }

    private static async Task AssertRejectedHintSkippedAsync(TransferSession session, FakeTransport transport,
        DeviceReconnectHint hint)
    {
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Candidate with { ReconnectHint = hint }]);
        // 一旦错误发起重连，立即结束替身的等待，让断言报告重复尝试而非等待认证超时。
        using var watch = new CancellationTokenSource();
        var attempted = transport.Receives.Reader.WaitToReadAsync(watch.Token).AsTask();
        var idle = UntilAsync(session, () => !session.IsAuthenticating);
        await Task.WhenAny(idle, attempted);
        watch.Cancel();
        if (transport.Receives.Reader.TryPeek(out var unexpected))
            unexpected.Reply.TrySetException(new TransferDeviceUnavailableException());
        await idle;
        Assert.IsNull(unexpected, "同一设备和路由的身份拒绝应跨认证时间生效。");
        Assert.IsEmpty(session.Devices);
    }

    [TestMethod]
    public async Task ForgetDuringDiscoveryDiscardsTheOutstandingCandidate()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        session.UpdateReconnectDevices(RememberedPhone(SavedHint));
        session.Start();
        var scan = await NextAsync(transport.Scans);
        Assert.AreEqual(SavedHint, transport.Remembered.Single().ReconnectHint);
        session.UpdateReconnectDevices(new([], null));
        scan.SetResult([Candidate]);
        await UntilAsync(session, () => !session.IsAuthenticating);
        Assert.IsEmpty(session.Devices);
        Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));

        session.Refresh();
        var next = await NextAsync(transport.Scans);
        Assert.IsEmpty(transport.Remembered);
        next.SetResult([]);
    }

    [TestMethod]
    public async Task WithdrawnHintStopsThePendingListenerAndIgnoresLateCallbacks()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var old = await StartReconnectAsync(session, transport);
        session.UpdateReconnectDevices(new([], null));
        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([]);
        await UntilAsync(session, () => !session.IsAuthenticating);
        Assert.IsTrue(old.Token.IsCancellationRequested);

        old.Authenticate(Verified);
        Assert.IsNull(await old.Confirm([new("late.txt", 1)]));
        Assert.IsEmpty(session.Devices);
        Assert.IsEmpty(session.Transfers);
        Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangedRouteRejectsLateAuthenticationAndStartsTheNewListener(bool sameEndpoint)
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var old = await StartReconnectAsync(session, transport);
        var moved = sameEndpoint
            ? SavedHint with { Gateway = "192.168.1.254" }
            : SavedHint with { Address = "192.168.1.21" };
        var candidate = Candidate with { Id = $"{moved.Address}:{moved.Port}", ReconnectHint = moved };
        session.UpdateReconnectDevices(RememberedPhone(moved));
        session.Refresh();
        var scan = await NextAsync(transport.Scans);
        Assert.AreEqual(moved, transport.Remembered.Single().ReconnectHint);

        var error = Assert.ThrowsExactly<TransferDeviceUnavailableException>(() => old.Authenticate(Verified));
        old.Reply.SetException(error);
        await UntilAsync(session, () => session.DiscoveryError != null);
        Assert.IsEmpty(session.Devices);

        scan.SetResult([candidate]);
        var replacement = await NextAsync(transport.Receives);
        Assert.AreEqual(candidate, replacement.Device);
        Assert.AreEqual(moved, replacement.Device.ReconnectHint);
        replacement.Authenticate(candidate with { Id = $"{candidate.Id}/{candidate.StableId}" });
        Assert.AreEqual(moved, session.Devices.Single().ReconnectHint);
    }

    [TestMethod]
    public async Task ReconnectWaitsForPauseCleanupAndRequiresANewGenerationAfterResume()
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport { Drain = drain.Task };
        await using var session = new TransferSession(transport, Destination, Accept);
        try
        {
            var original = await StartReconnectAsync(session, transport);
            original.Authenticate(Verified);
            var previous = session.Devices.Single();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = original.Token.Register(() => cancelled.TrySetResult());
            var pause = session.PauseAsync();
            var resume = session.ResumeAsync();
            await cancelled.Task.WaitAsync(Limit);
            Assert.IsEmpty(session.Devices);
            Assert.IsFalse(resume.IsCompleted);
            Assert.IsFalse(transport.Scans.Reader.TryPeek(out _));

            drain.SetResult();
            await Task.WhenAll(pause, resume).WaitAsync(Limit);
            var scan = await NextAsync(transport.Scans);
            Assert.AreEqual(SavedHint, transport.Remembered.Single().ReconnectHint);
            scan.SetResult([Candidate]);
            var current = await NextAsync(transport.Receives);
            original.Authenticate(Verified);
            Assert.IsEmpty(session.Devices);
            current.Authenticate(Verified);
            var online = session.Devices.Single();
            Assert.AreEqual(previous, online);
            Assert.IsFalse(previous.IsSameConnection(online));
            await Assert.ThrowsExactlyAsync<TransferDeviceUnavailableException>(() =>
                session.SendAsync(previous, ["stale.txt"]).WaitAsync(Limit));
            Assert.IsFalse(transport.Sends.Reader.TryPeek(out _));
        }
        finally { drain.TrySetResult(); }
    }

    [TestMethod]
    public async Task RenewedVerificationTimeKeepsTheConnectionWhileTheCatalogCatchesUp()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var first = await StartReconnectAsync(session, transport);
        var renewed = SavedHint with { VerifiedAt = SavedHint.VerifiedAt.AddMinutes(1) };
        first.Authenticate(Verified with { ReconnectHint = renewed });
        var previous = session.Devices.Single();
        Assert.AreEqual(renewed, previous.ReconnectHint);
        Assert.AreEqual(Destination, await first.Confirm([new("received.txt", 1)]));
        first.Reply.SetResult(["received.txt"]);

        // 收件完成可能早于 UI 将刚认证的时间写回目录。重建监听须继续使用同一条路由。
        var next = await NextAsync(transport.Receives);
        Assert.AreEqual(Candidate, next.Device);
        Assert.AreEqual(renewed, next.Device.ReconnectHint);
        session.UpdateReconnectDevices(RememberedPhone(renewed));
        var latest = renewed with { VerifiedAt = renewed.VerifiedAt.AddMinutes(1) };
        next.Authenticate(Verified with { ReconnectHint = latest });
        var online = session.Devices.Single();
        Assert.AreEqual(latest, online.ReconnectHint);
        Assert.IsTrue(previous.IsSameConnection(online));
    }

    [TestMethod]
    public async Task ManualRefreshRetriesTheHintAfterATemporaryRouteFailure()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept);
        var first = await StartReconnectAsync(session, transport);
        first.Reply.SetException(new LanAdapterException("网卡暂时不可用"));
        await UntilAsync(session, () => !session.IsAuthenticating && session.DiscoveryError != null);
        Assert.IsEmpty(session.Devices);

        session.Refresh();
        (await NextAsync(transport.Scans)).SetResult([Candidate]);
        var retry = await NextAsync(transport.Receives);
        Assert.AreEqual(SavedHint, retry.Device.ReconnectHint);
        Assert.IsEmpty(session.Devices);
        retry.Authenticate(Verified);
        Assert.AreEqual(Verified, session.Devices.Single());
        Assert.IsNull(session.DiscoveryError);
    }

    [TestMethod]
    public async Task BroadcastWakesTheBackoffEvenWhenTheScanStartedBeforeTheFailure()
    {
        var transport = new FakeTransport();
        await using var session = new TransferSession(transport, Destination, Accept)
        {
            InitialRetryDelay = TimeSpan.FromMinutes(1)
        };
        var first = await StartReconnectAsync(session, transport);
        session.Refresh();
        var scan = await NextAsync(transport.Scans);
        first.Reply.SetException(new TimeoutException());
        await UntilAsync(session, () => session.DiscoveryError != null);

        // 此时已在退避，只有新广播能唤醒监听，避免手动刷新本身掩盖问题。
        scan.SetResult([new(Candidate.Id, "已亮屏")]);
        var retry = await NextAsync(transport.Receives);
        Assert.AreEqual(Candidate.Id, retry.Device.Id);
        Assert.IsNull(retry.Device.ReconnectHint);
        Assert.IsEmpty(session.Devices);
        retry.Authenticate(Verified);
        Assert.AreEqual(Verified, session.Devices.Single());
        Assert.IsFalse(transport.Receives.Reader.TryPeek(out _));
    }
}
