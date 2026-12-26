using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed partial class DeviceSessionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly TransferDevice Phone = new("offline/phone", "测试手机");

    [TestMethod]
    public async Task PowerQueryDrainsOnSwitchWithoutBlockingRecentAppsOrReusingAnOldReading()
    {
        var peer = new FakeDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        using var page = new CancellationTokenSource();
        var first = session.GetDevicePowerAsync(page.Token);
        var old = await peer.PowerQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        Assert.AreSame(Phone, old.Device);

        var apps = session.GetRecentAppsAsync(default);
        var appsRequest = await peer.AppQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        await page.CancelAsync();
        Assert.IsTrue(old.Token.IsCancellationRequested);
        Assert.IsFalse(appsRequest.Token.IsCancellationRequested);
        appsRequest.Reply.SetResult([]);
        Assert.IsEmpty(await apps.WaitAsync(Limit));

        var next = session.GetDevicePowerAsync(default);
        Assert.IsFalse(peer.PowerQueries.Reader.TryPeek(out _));
        old.Reply.SetResult(new DevicePower(21, false));
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.WaitAsync(Limit));
        var current = await peer.PowerQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        current.Reply.SetResult(new DevicePower(72, true));
        Assert.AreEqual(new DevicePower(72, true), await next.WaitAsync(Limit));

        var last = session.GetDevicePowerAsync(default);
        var pending = await peer.PowerQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var signal = pending.Token.Register(cancelled.SetResult);
        var disconnect = session.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(Limit);
        Assert.IsFalse(disconnect.IsCompleted);
        pending.Reply.SetResult(null);
        await disconnect.WaitAsync(Limit);
        await Assert.ThrowsAsync<OperationCanceledException>(() => last.WaitAsync(Limit));
        Assert.Throws<ObjectDisposedException>(() => { _ = session.GetDevicePowerAsync(default); });
    }

    [TestMethod]
    public async Task RecentAppsQueriesStayOnThisPhoneAndDrainOnPickerCloseAndDisconnect()
    {
        var peer = new FakeDevice();
        await using var session = new DeviceSession(Phone, peer, peer);
        using var picker = new CancellationTokenSource();
        var first = session.GetRecentAppsAsync(picker.Token);
        var old = await peer.AppQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        Assert.AreSame(Phone, old.Device);
        await picker.CancelAsync();
        Assert.IsTrue(old.Token.IsCancellationRequested);
        var next = session.GetRecentAppsAsync(default);
        Assert.IsFalse(peer.AppQueries.Reader.TryPeek(out _));
        old.Reply.SetResult([new("test.old", "旧应用")]);
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.WaitAsync(Limit));

        var current = await peer.AppQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        current.Reply.SetResult([new("test.current", "新应用")]);
        Assert.AreEqual("test.current", (await next.WaitAsync(Limit)).Single().PackageName);
        var last = session.GetRecentAppsAsync(default);
        var pending = await peer.AppQueries.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = pending.Token.Register(cancelled.SetResult);
        var disconnect = session.DisposeAsync().AsTask();
        await cancelled.Task.WaitAsync(Limit);
        Assert.IsFalse(disconnect.IsCompleted);
        pending.Reply.SetResult([]);
        await disconnect.WaitAsync(Limit);
        await Assert.ThrowsAsync<OperationCanceledException>(() => last.WaitAsync(Limit));
        Assert.Throws<ObjectDisposedException>(() => { _ = session.GetRecentAppsAsync(default); });
        Assert.IsFalse(peer.Listening);
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
        Assert.IsFalse(peer.Screens.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task NotificationSelectionShrinksImmediatelyAndExpandsOnlyAfterNewConfirmation()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var updates = Channel.CreateUnbounded<NotificationSubscription>();
        var work = session.StartNotificationsAsync(["test.chat", "test.mail"], update => updates.Writer.TryWrite(update));
        var stream = await peer.NextNotificationsAsync();
        Assert.IsNotNull(stream.Selections);
        stream.Confirm(["test.chat", "test.mail"]);
        Assert.AreEqual(NotificationPhase.Confirmed, (await NextAsync()).Phase);
        stream.Receive(new("test.mail", "1", "首条", ""));
        Assert.AreEqual(NotificationPhase.Receiving, (await NextAsync()).Phase);

        string[] next = ["test.chat", "test.music"];
        Assert.IsTrue(session.UpdateNotificationPackages(next));
        next[1] = "test.mail";
        stream.Receive(new("test.mail", "2", "移除后", ""));
        stream.Receive(new("test.music", "3", "新增未授权", ""));
        stream.Confirm(["test.music"]);
        stream.Receive(new("test.music", "4", "旧回执", ""));
        var retained = await NextAsync();
        Assert.AreEqual(NotificationPhase.Confirmed, retained.Phase);
        Assert.AreEqual("test.chat", retained.Packages.Single());
        Assert.IsEmpty(retained.Deliveries);
        Assert.AreEqual(1, retained.SelectionVersion);
        Assert.HasCount(1, sink.Shown);
        var selection = await stream.Selections.ReadAsync().AsTask().WaitAsync(Limit);
        CollectionAssert.AreEqual(new[] { "test.chat", "test.music" }, selection.ToArray());
        stream.Receive(new("test.chat", "5", "保留的应用", ""));
        Assert.AreEqual(NotificationPhase.Receiving, (await NextAsync()).Phase);
        stream.Confirm(["test.chat", "test.mail"], 1);
        stream.Receive(new("test.mail", "6", "未选中", ""));
        stream.Confirm(["test.chat", "test.music"], 1);
        var expanded = await NextAsync();
        Assert.AreEqual(NotificationPhase.Receiving, expanded.Phase);
        Assert.HasCount(2, expanded.Packages);
        stream.Receive(new("test.music", "7", "新确认", ""));
        CollectionAssert.AreEqual(new[] { "1", "5", "7" }, sink.Shown.Select(item => item.Tag).ToArray());
        Assert.IsTrue(session.UpdateNotificationPackages(selection));
        Assert.IsFalse(stream.Selections.TryPeek(out _));
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
        Assert.IsFalse(stream.Token.IsCancellationRequested);
        Assert.IsFalse(sink.Disposing.Task.IsCompleted);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
        Assert.IsFalse(session.UpdateNotificationPackages(["test.chat"]));
        Assert.IsTrue(sink.Disposing.Task.IsCompletedSuccessfully);

        Task<NotificationSubscription> NextAsync() => updates.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task LatestProtocolSnapshotReplacesLocalIntersectionAfterTwoRapidEdits()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var work = session.StartNotificationsAsync(["test.a"], _ => { });
        var stream = await peer.NextNotificationsAsync();
        stream.Confirm(["test.a"]);
        Assert.IsTrue(session.UpdateNotificationPackages(["test.a", "test.b"]));
        Assert.IsTrue(session.UpdateNotificationPackages(["test.a", "test.b", "test.c"]));
        // 旧版本的 B 成功、A 撤销均被过滤。最新版本首个快照必须能取代本地的 A。
        stream.Confirm(["test.a", "test.b"], 1);
        stream.Confirm(["test.b"], 1);
        stream.Receive(new("test.b", "early", "旧版本", ""));
        stream.Confirm(["test.b"], 2);
        stream.Confirm(["test.c"], 2);
        stream.Receive(new("test.a", "revoked", "已撤销", ""));
        stream.Receive(new("test.b", "current", "当前", ""));
        stream.Receive(new("test.c", "conflict", "同版冲突", ""));
        Assert.AreEqual("current", sink.Shown.Single().Tag);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task OnlyANewerSelectionCanRestartAfterTheOldSelectionFails(bool stop, bool revoked)
    {
        var peer = new FakeDevice();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeNotificationSink(release.Task);
        var next = new FakeNotificationSink();
        var sinks = new Queue<FakeNotificationSink>([first, next]);
        await using var session = new DeviceSession(Phone, peer, peer, () => sinks.Dequeue());
        var work = session.StartNotificationsAsync(["test.a"], _ => { });
        var old = await peer.NextNotificationsAsync();

        // 模拟手机已放弃当前选择、仍在等待退订完成。用户的两次保存未被协议循环处理。
        Assert.IsTrue(session.UpdateNotificationPackages(["test.b"]));
        Assert.IsTrue(session.UpdateNotificationPackages(["test.c"]));
        old.Finish.SetException(new NotificationUnavailableException("拒绝") { FailedSelectionVersion = revoked ? null : 0 });
        await first.Disposing.Task.WaitAsync(Limit);
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
        if (stop) session.StopNotifications();
        release.SetResult();

        if (stop || revoked)
        {
            Assert.AreEqual(stop ? null : "拒绝", await work.WaitAsync(Limit));
            Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
            return;
        }

        var active = await peer.NextNotificationsAsync();
        Assert.AreEqual("test.c", active.Packages.Single());
        active.Confirm(["test.c"]);
        old.Receive(new("test.a", "old", "", "旧会话"));
        active.Receive(new("test.c", "new", "", "新会话"));
        Assert.IsEmpty(first.Shown);
        Assert.AreEqual("new", next.Shown.Single().Tag);
        active.Finish.SetException(new NotificationUnavailableException("未安装") { FailedSelectionVersion = 0 });
        Assert.AreEqual("未安装", await work.WaitAsync(Limit));
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task NotificationRemovalAndReselectionCannotRestoreOldPermission()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        Assert.IsFalse(session.UpdateNotificationPackages(["test.chat"]));
        var work = session.StartNotificationsAsync(["test.chat"], _ => { });
        var stream = await peer.NextNotificationsAsync();
        stream.Confirm(["test.chat"]);
        Assert.Throws<ArgumentException>(() => session.UpdateNotificationPackages([]));
        Assert.Throws<ArgumentException>(() => session.UpdateNotificationPackages(["test.chat", "*"]));
        Assert.IsTrue(session.UpdateNotificationPackages(["test.mail"]));
        Assert.IsTrue(session.UpdateNotificationPackages(["test.chat"]));
        Assert.AreEqual("test.mail", (await stream.Selections!.ReadAsync().AsTask().WaitAsync(Limit)).Single());
        Assert.AreEqual("test.chat", (await stream.Selections.ReadAsync().AsTask().WaitAsync(Limit)).Single());
        stream.Confirm(["test.chat"]);
        stream.Receive(new("test.chat", "1", "过期回执", ""));
        stream.Confirm(["test.mail"], 1);
        stream.Receive(new("test.mail", "2", "上次选择", ""));
        stream.Confirm([], 1);
        Assert.IsEmpty(sink.Shown);
        stream.Confirm(["test.chat"], 2);
        stream.Receive(new("test.chat", "3", "重新确认", ""));
        Assert.AreEqual("3", sink.Shown.Single().Tag);
        Assert.IsTrue(session.UpdateNotificationPackages(["test.notes"]));
        stream.Confirm(["test.notes"], 3);
        stream.Receive(new("test.notes", "4", "完全换选", ""));
        Assert.AreEqual("4", sink.Shown.Last().Tag);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task NotificationsOnlyShowConfirmedApplicationsAndRejectConflictingLists()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var ready = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        string[] requested = ["test.chat", "test.mail"];
        var work = session.StartNotificationsAsync(requested, state => ready.TrySetResult(state.Packages));
        requested[0] = "test.other";
        var channel = await peer.NextNotificationsAsync();
        Assert.AreSame(Phone, channel.Device);
        CollectionAssert.AreEqual(new[] { "test.chat", "test.mail" }, channel.Packages.ToArray());

        var message = new PhoneNotification("test.chat", "tag", "标题", "正文");
        channel.Receive(message);
        channel.Confirm(null!);
        channel.Confirm(["test.chat", "test.chat"]);
        channel.Confirm(["test.chat", "test.other"]);
        channel.Receive(message);
        Assert.IsEmpty(sink.Shown);

        string[] accepted = ["test.chat"];
        channel.Confirm(accepted);
        accepted[0] = "test.mail";
        channel.Confirm(["test.mail"]);
        channel.Receive(null!);
        channel.Receive(new("test.mail", "tag", "未确认", ""));
        channel.Receive(new("test.Chat", "tag", "包名不同", ""));
        channel.Receive(new("test.chat", "", "无标识", ""));
        channel.Receive(new("test.chat", "tag", " ", ""));
        channel.Receive(message);
        var confirmed = await ready.Task.WaitAsync(Limit);
        Assert.AreEqual("test.chat", confirmed.Single());
        Assert.AreSame(message, sink.Shown.Single());
        Assert.IsFalse(peer.Listening);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
        Assert.IsTrue(sink.Disposing.Task.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task FirstNotificationIsReportedOnceAfterDisplayAndAnotherAppMayBeConfirmedLater()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var updates = Channel.CreateUnbounded<NotificationSubscription>();
        var work = session.StartNotificationsAsync(["test.mail", "test.chat"], state => updates.Writer.TryWrite(state));
        var channel = await peer.NextNotificationsAsync();
        channel.Update(new([], NotificationPhase.AwaitingPermission));
        Assert.AreEqual(NotificationPhase.AwaitingPermission, (await NextAsync()).Phase);
        channel.Confirm(["test.mail"]);
        var first = await NextAsync();
        Assert.AreEqual(NotificationPhase.Confirmed, first.Phase);
        Assert.AreEqual("test.mail", first.Packages.Single());
        channel.Receive(new("test.chat", "1", "未授权", ""));
        Assert.IsFalse(updates.Reader.TryPeek(out _));
        channel.Receive(new("test.mail", "1", "邮件", ""));
        Assert.AreEqual(NotificationPhase.Receiving, (await NextAsync()).Phase);
        Assert.AreEqual("test.mail", sink.Shown.Single().PackageName);
        channel.Confirm(["test.mail", "test.chat"]);
        var expanded = await NextAsync();
        Assert.AreEqual(NotificationPhase.Receiving, expanded.Phase);
        Assert.AreEqual(2, expanded.Packages.Count);
        Assert.AreEqual("test.mail", expanded.Deliveries.Keys.Single());
        channel.Receive(new("test.chat", "2", "聊天", ""));
        var both = await NextAsync();
        Assert.HasCount(2, both.Deliveries);
        Assert.HasCount(1, expanded.Deliveries);
        Assert.IsNull(both.Deliveries["test.chat"]);
        channel.Receive(new("test.chat", "3", "同一应用", ""));
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
        Assert.IsFalse(updates.Reader.TryPeek(out _));
        CollectionAssert.AreEqual(new[] { "邮件", "聊天", "同一应用" }, sink.Shown.Select(item => item.Title).ToArray());

        Task<NotificationSubscription> NextAsync() => updates.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task MissingAppHintsFollowSelectionAndCannotGrantOrRevokeDelivery()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var updates = Channel.CreateUnbounded<NotificationSubscription>();
        var work = session.StartNotificationsAsync(["test.chat", "test.mail"], state => updates.Writer.TryWrite(state));
        var channel = await peer.NextNotificationsAsync();
        channel.Confirm(["test.chat"]);
        Assert.IsEmpty((await NextAsync()).NotInstalled);

        string[] missing = ["test.chat", "test.mail", "test.unselected", "test.mail"];
        channel.Update(new(["test.chat"]) { NotInstalled = missing });
        missing[1] = missing[3] = "test.other";
        Assert.AreEqual("test.mail", (await NextAsync()).NotInstalled.Single());
        channel.Receive(new("test.mail", "blocked", "未安装", ""));
        channel.Receive(new("test.chat", "allowed", "已确认", ""));
        var received = await NextAsync();
        Assert.AreEqual("test.mail", received.NotInstalled.Single());
        Assert.AreEqual("allowed", sink.Shown.Single().Tag);
        Assert.AreEqual(NotificationPhase.Receiving, received.Phase);

        Assert.IsTrue(session.UpdateNotificationPackages(["test.chat", "test.music"]));
        Assert.IsEmpty((await NextAsync()).NotInstalled);
        channel.Update(new(["test.chat"]) { NotInstalled = ["test.music"] });
        channel.Update(new(["test.chat"]) { NotInstalled = ["test.music"], SelectionVersion = 1 });
        Assert.AreEqual("test.music", (await NextAsync()).NotInstalled.Single());
        channel.Confirm(["test.chat", "test.music"], 1);
        var confirmed = await NextAsync();
        Assert.IsEmpty(confirmed.NotInstalled);
        Assert.AreEqual("test.chat", confirmed.Deliveries.Keys.Single());
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));

        Task<NotificationSubscription> NextAsync() => updates.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task DisplayErrorIsIsolatedPerAppAndClearsAfterItsNextSuccessfulNotification()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        var updates = Channel.CreateUnbounded<NotificationSubscription>();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var work = session.StartNotificationsAsync(["test.a", "test.b"], update => updates.Writer.TryWrite(update));
        var stream = await peer.NextNotificationsAsync();
        stream.Confirm(["test.a", "test.b"]);
        Assert.IsEmpty((await NextAsync()).Deliveries);
        const string hint = "Windows 提交通知失败";
        sink.ShowError = new NotificationDisplayException(hint);
        stream.Receive(new("test.a", "1", "不应出现在状态里", ""));
        var first = await NextAsync();
        Assert.AreEqual(NotificationPhase.Confirmed, first.Phase);
        Assert.AreEqual(hint, first.Deliveries["test.a"]);
        Assert.IsEmpty(sink.Shown);
        sink.ShowError = null;
        stream.Receive(new("test.b", "2", "其他应用", ""));
        var second = await NextAsync();
        Assert.AreEqual(NotificationPhase.Receiving, second.Phase);
        Assert.AreEqual(hint, second.Deliveries["test.a"]);
        Assert.IsNull(second.Deliveries["test.b"]);
        stream.Receive(new("test.a", "3", "新消息", ""));
        var current = await NextAsync();
        Assert.IsNull(current.Deliveries["test.a"]);
        Assert.IsNull(current.Deliveries["test.b"]);
        Assert.HasCount(2, sink.Shown);
        sink.ShowError = new NotificationUnavailableException("系统已关闭通知");
        Assert.Throws<NotificationUnavailableException>(() => stream.Receive(new("test.a", "4", "暂停", "")));
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));

        Task<NotificationSubscription> NextAsync() => updates.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task RevokedApplicationsAreRemovedBeforeAnyFurtherDelivery()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var updates = Channel.CreateUnbounded<NotificationSubscription>();
        var work = session.StartNotificationsAsync(["test.mail", "test.chat"], state => updates.Writer.TryWrite(state));
        var channel = await peer.NextNotificationsAsync();
        channel.Update(new(["test.mail"], NotificationPhase.Receiving));
        channel.Receive(new("test.mail", "1", "尚未确认", ""));
        channel.Confirm(["test.mail", "test.chat"]);
        Assert.AreEqual(2, (await NextAsync()).Packages.Count);
        channel.Confirm(["test.mail"]);
        channel.Receive(new("test.chat", "2", "已经撤销", ""));
        Assert.AreEqual("test.mail", (await NextAsync()).Packages.Single());
        channel.Confirm([]);
        channel.Receive(new("test.mail", "3", "全部撤销", ""));
        Assert.IsEmpty((await NextAsync()).Packages);
        Assert.IsEmpty(sink.Shown);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));

        Task<NotificationSubscription> NextAsync() => updates.Reader.ReadAsync().AsTask().WaitAsync(Limit);
    }

    [TestMethod]
    public async Task EmptyPhoneAuthorizationReportsDenialAndDoesNotAcceptLaterMessages()
    {
        var peer = new FakeDevice();
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var ready = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = session.StartNotificationsAsync(["test.chat"], state => ready.SetResult(state.Packages));
        var channel = await peer.NextNotificationsAsync();
        channel.Confirm([]);
        Assert.IsEmpty(await ready.Task.WaitAsync(Limit));
        channel.Confirm(["test.chat"]);
        channel.Receive(new("test.chat", "tag", "未授权", ""));
        Assert.IsEmpty(sink.Shown);
        session.StopNotifications();
        Assert.IsNull(await work.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task NotificationRestartWaitsForCleanupAndSkipsCancelledStarts()
    {
        var peer = new FakeDevice();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSink = new FakeNotificationSink(release.Task);
        var secondSink = new FakeNotificationSink();
        var opened = 0;
        await using var session = new DeviceSession(Phone, peer, peer,
            () => Interlocked.Increment(ref opened) == 1 ? firstSink : secondSink);
        var first = session.StartNotificationsAsync(["test.chat"], _ => { });
        var old = await peer.NextNotificationsAsync();
        old.Confirm(["test.chat"]);
        session.StopNotifications();
        session.StopNotifications();
        var cancelled = session.StartNotificationsAsync(["test.other"], _ => Assert.Fail());
        session.StopNotifications();
        var current = session.StartNotificationsAsync(["test.mail"], _ => { });
        await firstSink.Disposing.Task.WaitAsync(Limit);
        Assert.IsTrue(old.Token.IsCancellationRequested);
        Assert.AreEqual(1, opened);
        Assert.IsFalse(current.IsCompleted);

        release.SetResult();
        Assert.IsNull(await first.WaitAsync(Limit));
        Assert.IsNull(await cancelled.WaitAsync(Limit));
        var active = await peer.NextNotificationsAsync();
        Assert.AreEqual(2, opened);
        Assert.AreEqual("test.mail", active.Packages.Single());
        active.Confirm(["test.mail"]);
        old.Receive(new("test.chat", "old", "已停止", ""));
        active.Receive(new("test.mail", "new", "", "新消息"));
        Assert.IsEmpty(firstSink.Shown);
        Assert.AreEqual("new", secondSink.Shown.Single().Tag);
        session.StopNotifications();
        Assert.IsNull(await current.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task RemoteCloseInvalidatesNotificationsBeforeSinkCleanupAndAllowsRetry()
    {
        var peer = new FakeDevice();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new FakeNotificationSink(release.Task);
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var work = session.StartNotificationsAsync(["test.chat"], _ => { });
        var old = await peer.NextNotificationsAsync();
        old.Confirm(["test.chat"]);
        old.Finish.SetResult();
        await sink.Disposing.Task.WaitAsync(Limit);
        old.Receive(new("test.chat", "late", "清理中", ""));
        release.SetResult();
        Assert.IsNotNull(await work.WaitAsync(Limit));

        var previous = sink;
        sink = new FakeNotificationSink();
        var retry = session.StartNotificationsAsync(["test.chat"], _ => { });
        var active = await peer.NextNotificationsAsync();
        old.Confirm(["test.chat"]);
        old.Receive(new("test.chat", "late", "上次连接", ""));
        Assert.IsEmpty(previous.Shown);
        Assert.IsEmpty(sink.Shown);
        active.Confirm(["test.chat"]);
        active.Receive(new("test.chat", "new", "本次连接", ""));
        Assert.AreEqual("new", sink.Shown.Single().Tag);
        session.StopNotifications();
        Assert.IsNull(await retry.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task ConcurrentNotificationStartsAndDisposalsShareOneSubscription()
    {
        var peer = new FakeDevice();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new FakeNotificationSink(release.Task);
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        var starts = new Task<string?>[8];
        var confirmations = 0;
        Parallel.For(0, starts.Length, i =>
            starts[i] = session.StartNotificationsAsync(["test.chat"], _ => Interlocked.Increment(ref confirmations)));
        Assert.IsTrue(starts.All(task => ReferenceEquals(starts[0], task)));
        var channel = await peer.NextNotificationsAsync();
        var offline = session.DisposeAsync().AsTask();
        var signOut = session.DisposeAsync().AsTask();
        await sink.Disposing.Task.WaitAsync(Limit);
        Assert.IsTrue(channel.Token.IsCancellationRequested);
        Assert.IsFalse(offline.IsCompleted);
        Assert.IsFalse(signOut.IsCompleted);
        channel.Confirm(["test.chat"]);
        channel.Receive(new("test.chat", "late", "已离线", ""));
        Assert.Throws<ObjectDisposedException>(() => { _ = session.StartNotificationsAsync(["test.chat"], _ => { }); });
        release.SetResult();
        await Task.WhenAll(offline, signOut).WaitAsync(Limit);
        Assert.IsNull(await starts[0]);
        Assert.AreEqual(0, confirmations);
        Assert.IsEmpty(sink.Shown);
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task InvalidNotificationStartAndCallbackFailureDoNotLeaveASubscription()
    {
        var peer = new FakeDevice();
        await using var unavailable = new DeviceSession(Phone, peer, peer);
        Assert.IsNotNull(await unavailable.StartNotificationsAsync(["test.chat"], _ => Assert.Fail()).WaitAsync(Limit));
        var sink = new FakeNotificationSink();
        await using var session = new DeviceSession(Phone, peer, peer, () => sink);
        Assert.Throws<ArgumentException>(() => { _ = session.StartNotificationsAsync([], _ => { }); });
        Assert.Throws<ArgumentNullException>(() => { _ = session.StartNotificationsAsync(["test.chat"], null!); });
        Assert.IsFalse(peer.Notifications.Reader.TryPeek(out _));
        var work = session.StartNotificationsAsync(["test.chat"], _ => throw new InvalidOperationException("private"));
        var channel = await peer.NextNotificationsAsync();
        channel.Confirm(["test.chat"]);
        var error = await work.WaitAsync(Limit);
        Assert.IsNotNull(error);
        Assert.IsFalse(error.Contains("private"));
        Assert.IsTrue(channel.Token.IsCancellationRequested);
        Assert.IsTrue(sink.Disposing.Task.IsCompletedSuccessfully);
    }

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

    private sealed record NotificationChannel(TransferDevice Device, IReadOnlyList<string> Packages,
        Action<NotificationSubscription> Update, Action<PhoneNotification> Receive, CancellationToken Token,
        ChannelReader<IReadOnlyList<string>>? Selections)
    {
        internal void Confirm(IReadOnlyList<string> packages, int version = 0) =>
            Update(new(packages) { SelectionVersion = version });
        internal TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeNotificationSink(Task? cleanup = null) : IPhoneNotificationSink
    {
        public List<PhoneNotification> Shown { get; } = [];
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? ShowError { get; set; }
        public void Show(PhoneNotification notification)
        {
            if (ShowError != null) throw ShowError;
            Shown.Add(notification);
        }

        public async ValueTask DisposeAsync()
        {
            Disposing.SetResult();
            if (cleanup != null) await cleanup.WaitAsync(Limit);
        }
    }

    private sealed record Screen(Action<ReadOnlyMemory<byte>> Display, CancellationToken Token, bool Exclusive,
        ChannelReader<ScreenInput> Input)
    {
        internal TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record AppQuery(TransferDevice Device, CancellationToken Token)
    {
        internal TaskCompletionSource<IReadOnlyList<RecentPhoneApp>> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PowerQuery(TransferDevice Device, CancellationToken Token)
    {
        internal TaskCompletionSource<DevicePower?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private class FakeDevice : IDeviceTransport, ITextClipboard, IRecentAppsTransport, IDevicePowerTransport
    {
        public Channel<PowerQuery> PowerQueries { get; } = Channel.CreateUnbounded<PowerQuery>();

        public Task<DevicePower?> GetDevicePowerAsync(TransferDevice device, CancellationToken cancellationToken)
        {
            var query = new PowerQuery(device, cancellationToken);
            PowerQueries.Writer.TryWrite(query);
            return query.Reply.Task.WaitAsync(Limit);
        }

        public Channel<AppQuery> AppQueries { get; } = Channel.CreateUnbounded<AppQuery>();

        public Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(TransferDevice device, CancellationToken cancellationToken)
        {
            var query = new AppQuery(device, cancellationToken);
            AppQueries.Writer.TryWrite(query);
            return query.Reply.Task.WaitAsync(Limit);
        }

        public Channel<NotificationChannel> Notifications { get; } = Channel.CreateUnbounded<NotificationChannel>();
        public Task<NotificationChannel> NextNotificationsAsync() => Notifications.Reader.ReadAsync().AsTask().WaitAsync(Limit);

        public Task SyncNotificationsAsync(TransferDevice device, IReadOnlyList<string> packages,
            Action<NotificationSubscription> subscribed, Action<PhoneNotification> received, CancellationToken cancellationToken,
            ChannelReader<IReadOnlyList<string>>? selections = null)
        {
            var channel = new NotificationChannel(device, packages, subscribed, received, cancellationToken, selections);
            Notifications.Writer.TryWrite(channel);
            return channel.Finish.Task.WaitAsync(cancellationToken);
        }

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
