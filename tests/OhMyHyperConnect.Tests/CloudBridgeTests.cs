using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed partial class CloudBridgeTests
{
    private const string Parent = @"X:\模拟位置";
    private const string Account = "offline/account-a";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly CloudItem File = new("file", "文件.txt", false, 1, null, null);
    private static readonly CloudBridgeStatus SignedIn = new(true, false, null, 0);
    private static readonly CloudBridgeStatus SignedOut = new(false, false, null, 0);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [TestMethod]
    public async Task OpenFolderUsesOnlyTheActiveConnectionAndDoesNotRefreshTheCloud()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.OpenFolderAsync(None));
        await bridge.ConnectAsync(Parent, None);
        var connected = bridge.Status;
        var steps = new List<string>();
        cloud.Before = (step, _) =>
        {
            steps.Add(step);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => bridge.OpenFolderAsync(new(true)));
        await bridge.OpenFolderAsync(None);
        CollectionAssert.AreEqual(new[] { "Open" }, steps);
        Assert.AreEqual(connected, bridge.Status);
        await bridge.DisconnectAsync(None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.OpenFolderAsync(None));
    }

    [TestMethod]
    public async Task OnlyRestoreWithAnAccountAndConsentReconnects()
    {
        var cloud = new FakeCloud { AccountId = null };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.AreEqual(0, cloud.LoadCount);
        cloud.AccountId = Account;
        await bridge.RestoreAsync(None);
        Assert.AreEqual(SignedIn, bridge.Status);
        Assert.AreEqual(0, cloud.ConnectCount);
        await bridge.ConnectAsync(Parent, None);
        var root = bridge.Status.RootPath;
        Assert.IsNotNull(root);
        Assert.AreEqual(Parent, Path.GetDirectoryName(root));
        StringAssert.StartsWith(Path.GetFileName(root), "小米云盘");
        Assert.IsFalse(root.Contains("account-a"));
        Assert.AreEqual(Parent, cloud.Folders[Account]);
        Assert.AreEqual(1, bridge.Status.ItemCount);
        await bridge.DisposeAsync();
        CollectionAssert.AreEqual(new[] { false }, cloud.Disconnects);
        Assert.AreEqual(0, cloud.SignOutCount);
        Assert.AreEqual(Parent, cloud.Folders[Account]);

        await using var next = cloud.Open();
        await next.RestoreAsync(None);
        Assert.AreEqual(new CloudBridgeStatus(true, true, root, 1), next.Status);
        Assert.AreEqual(1, cloud.SaveCount);
        await next.DisconnectAsync(None);
        Assert.AreEqual(SignedIn, next.Status);
        Assert.IsTrue(cloud.Disconnects.Last());
        Assert.IsFalse(cloud.Folders.ContainsKey(Account));
        await next.RestoreAsync(None);
        Assert.AreEqual(SignedIn, next.Status);
        Assert.AreEqual(2, cloud.ConnectCount);
    }

    [TestMethod]
    public async Task ChangingAccountRejectsOldCallbacksEvenWhenReusingTheSameParent()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var root = bridge.Status.RootPath;
        var old = cloud.Download!;
        cloud.AccountId = "offline/account-b";
        var qrShown = false;
        await bridge.SignInAsync(bytes =>
        {
            qrShown = !bytes.IsEmpty;
            return Task.CompletedTask;
        }, None);
        Assert.IsTrue(qrShown);
        Assert.AreEqual(SignedIn, bridge.Status);
        await bridge.ConnectAsync(Parent, None);
        Assert.AreNotEqual(root, bridge.Status.RootPath);
        Assert.AreEqual(cloud.AccountId, cloud.ConnectedAccount);
        await Assert.ThrowsAsync<OperationCanceledException>(() => old(File, Stream.Null, None));
        await cloud.Download!(File, Stream.Null, None);
        Assert.AreEqual(1, cloud.DownloadCount);
        await bridge.SignOutAsync(None);
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.AreEqual(1, cloud.SignOutCount);
        Assert.AreEqual(Parent, cloud.Folders[Account]);
        Assert.IsFalse(cloud.Folders.ContainsKey(cloud.AccountId));
        CollectionAssert.AreEqual(new[] { true, true }, cloud.Disconnects);
    }

    [TestMethod]
    [DataRow("Connect", false)]
    [DataRow("List", false)]
    [DataRow("Apply", false)]
    [DataRow("Save", false)]
    [DataRow("Connect", true)]
    [DataRow("List", true)]
    [DataRow("Apply", true)]
    [DataRow("Save", true)]
    public async Task FailedFirstConnectionRollsBackAndAllowsRetry(string stage, bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        cloud.Before = (step, token) =>
        {
            if (step != stage) return Task.CompletedTask;
            if (cancel) stop.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException();
        };
        Task Connect() => bridge.ConnectAsync(Parent, stop.Token);
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(Connect);
        else await Assert.ThrowsExactlyAsync<InvalidDataException>(Connect);
        Assert.AreEqual(SignedIn, bridge.Status);
        Assert.AreEqual(0, cloud.Folders.Count);
        Assert.AreEqual(1, cloud.RollbackCount);
        Assert.AreEqual(0, cloud.Disconnects.Count);
        var old = cloud.Download!;
        cloud.Before = null;
        await bridge.ConnectAsync(Parent, None);
        await Assert.ThrowsAsync<OperationCanceledException>(() => old(File, Stream.Null, None));
        Assert.IsTrue(bridge.Status.IsConnected);
        Assert.AreEqual(2, cloud.ConnectCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FailedRollbackRetriesWithoutUnregisteringAnExistingRoot(bool reconnect)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        cloud.Before = (step, _) => step switch
        {
            "Apply" => throw new InvalidDataException(),
            "Rollback" => throw new IOException(),
            _ => Task.CompletedTask
        };
        await Assert.ThrowsExactlyAsync<IOException>(() => bridge.ConnectAsync(Parent, None));
        Assert.AreEqual(SignedIn, bridge.Status);
        Assert.AreEqual(1, cloud.RollbackCount);
        cloud.Before = null;
        if (reconnect)
        {
            await bridge.ConnectAsync(Parent, None);
            Assert.IsTrue(bridge.Status.IsConnected);
            Assert.AreEqual(2, cloud.ConnectCount);
        }
        else await bridge.DisposeAsync();
        Assert.AreEqual(2, cloud.RollbackCount);
        Assert.AreEqual(0, cloud.Disconnects.Count);
    }

    [TestMethod]
    public async Task ExpiryDuringFirstConnectionRollsBackBeforeSigningOut()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        cloud.Before = (step, _) => step == "List" ? throw new CloudLoginRequiredException() : Task.CompletedTask;
        await Assert.ThrowsExactlyAsync<CloudLoginRequiredException>(() => bridge.ConnectAsync(Parent, None));
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.AreEqual(1, cloud.SignOutCount);
        Assert.AreEqual(1, cloud.RollbackCount);
        Assert.AreEqual(0, cloud.Disconnects.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancelledOrFailedRestorePreservesExistingRegistrationAndConsent(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        cloud.Before = (step, _) =>
        {
            if (step != "Apply") return Task.CompletedTask;
            if (!cancel) throw new IOException();
            stop.Cancel();
            return Task.CompletedTask;
        };
        await using (var bridge = cloud.Open())
        {
            if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => bridge.RestoreAsync(stop.Token));
            else await Assert.ThrowsExactlyAsync<IOException>(() => bridge.RestoreAsync(stop.Token));
            Assert.AreEqual(SignedIn, bridge.Status);
        }
        Assert.AreEqual(Parent, cloud.Folders[Account]);
        Assert.AreEqual(0, cloud.RollbackCount);
        CollectionAssert.AreEqual(new[] { false }, cloud.Disconnects);
        cloud.Before = null;
        await using var next = cloud.Open();
        await next.RestoreAsync(None);
        Assert.IsTrue(next.Status.IsConnected);
    }

    [TestMethod]
    public async Task FailedManualResumeStillSuspendsTheRememberedRoot()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        cloud.Before = (step, _) => step == "Apply" ? throw new IOException() : Task.CompletedTask;
        await using var bridge = cloud.Open();
        await Assert.ThrowsExactlyAsync<IOException>(() => bridge.RestoreAsync(None));
        await Assert.ThrowsExactlyAsync<IOException>(() => bridge.ConnectAsync(Parent, None));
        CollectionAssert.AreEqual(new[] { false, false }, cloud.Disconnects);
        Assert.AreEqual(0, cloud.RollbackCount);
        Assert.AreEqual(Parent, cloud.Folders[Account]);
        cloud.Before = null;
        await bridge.ConnectAsync(Parent, None);
        Assert.IsTrue(bridge.Status.IsConnected);
    }

    [TestMethod]
    [DataRow("Disconnect")]
    [DataRow("SignOut")]
    [DataRow("Switch")]
    [DataRow("Retry")]
    public async Task InterruptedRestoreKeepsRegistrationOnlyForTheSameRoot(string action)
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        cloud.Before = (step, _) => step == "Apply" ? throw new IOException() : Task.CompletedTask;
        await using var bridge = cloud.Open();
        await Assert.ThrowsExactlyAsync<IOException>(() => bridge.RestoreAsync(None));
        cloud.Before = null;
        await (action switch
        {
            "Disconnect" => bridge.DisconnectAsync(None),
            "SignOut" => bridge.SignOutAsync(None),
            "Switch" => bridge.ConnectAsync(@"X:\新目录", None),
            _ => bridge.RestoreAsync(None)
        });
        if (action == "Retry") CollectionAssert.AreEqual(new[] { false }, cloud.Disconnects);
        else CollectionAssert.AreEqual(new[] { false, true }, cloud.Disconnects);
        Assert.AreEqual(action is "Retry" or "Switch", bridge.Status.IsConnected);
        Assert.AreEqual(action != "SignOut", bridge.Status.IsSignedIn);
    }

    [TestMethod]
    public async Task FailedPreferenceRemovalRetriesOnCloseBeforeNextStartup()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using (var bridge = cloud.Open())
        {
            await bridge.RestoreAsync(None);
            cloud.Before = (step, _) => step == "Save" ? throw new IOException() : Task.CompletedTask;
            await Assert.ThrowsExactlyAsync<IOException>(() => bridge.DisconnectAsync(None));
            Assert.IsFalse(bridge.Status.IsConnected);
            cloud.Before = null;
        }
        await using var next = cloud.Open();
        await next.RestoreAsync(None);
        Assert.AreEqual(SignedIn, next.Status);
        Assert.AreEqual(1, cloud.ConnectCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedUnregisterStillForgetsConsentAndRetriesCleanupOnClose(bool signOut)
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using (var bridge = cloud.Open())
        {
            await bridge.RestoreAsync(None);
            await Assert.ThrowsAsync<OperationCanceledException>(() => bridge.DisconnectAsync(new(true)));
            Assert.IsTrue(bridge.Status.IsConnected);
            Assert.AreEqual(Parent, cloud.Folders[Account]);
            cloud.Before = (step, _) => step == "Disconnect" ? throw new IOException() : Task.CompletedTask;
            await Assert.ThrowsExactlyAsync<IOException>(() =>
                signOut ? bridge.SignOutAsync(None) : bridge.DisconnectAsync(None));
            Assert.AreEqual(signOut ? SignedOut : SignedIn, bridge.Status);
            Assert.AreEqual(signOut ? 1 : 0, cloud.SignOutCount);
            Assert.IsFalse(cloud.Folders.ContainsKey(Account));
            await Assert.ThrowsAsync<OperationCanceledException>(() => cloud.Download!(File, Stream.Null, None));
            cloud.Before = null;
        }
        CollectionAssert.AreEqual(new[] { true, true }, cloud.Disconnects);
        await using var next = cloud.Open();
        await next.RestoreAsync(None);
        Assert.IsFalse(next.Status.IsConnected);
    }

    [TestMethod]
    public async Task DisconnectCancelsActiveAndQueuedWorkAndDrainsDownloadsBeforeReconnect()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        var old = cloud.Download!;
        var cancelled = Signal();
        var release = Signal();
        var listing = Signal();
        cloud.Before = async (step, token) =>
        {
            if (step == "List")
            {
                listing.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (step == "Download")
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally
                {
                    cancelled.TrySetResult();
                    await release.Task.WaitAsync(Limit);
                }
            }
        };
        var download = old(File, Stream.Null, None);
        var refresh = bridge.RefreshAsync(None);
        await listing.Task.WaitAsync(Limit);
        var queued = bridge.ConnectAsync(@"X:\旧请求", None);
        var disconnect = bridge.DisconnectAsync(None);
        await cancelled.Task.WaitAsync(Limit);
        var reconnect = bridge.ConnectAsync(Parent, None);
        Assert.IsFalse(disconnect.IsCompleted);
        Assert.IsFalse(reconnect.IsCompleted);
        cloud.Before = null;
        release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => download.WaitAsync(Limit));
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh.WaitAsync(Limit));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Limit));
        await Task.WhenAll(disconnect, reconnect).WaitAsync(Limit);
        await Assert.ThrowsAsync<OperationCanceledException>(() => old(File, Stream.Null, None));
        Assert.AreEqual(2, cloud.ConnectCount);
        Assert.IsTrue(bridge.Status.IsConnected);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task OnlyBackgroundExpiryNotifiesAfterSignOut(bool background, bool failUnregister)
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        var download = cloud.Download!;
        var notified = Signal();
        var signingOut = Signal();
        var release = Signal();
        var events = 0;
        bridge.AuthorizationExpired += () =>
        {
            events++;
            if (bridge.Status == SignedOut && cloud.SignOutCount == 1 && cloud.Disconnects.SequenceEqual([true]))
                notified.TrySetResult();
        };
        cloud.Before = (step, _) =>
        {
            if (step == (background ? "Download" : "List")) throw new CloudLoginRequiredException();
            if (failUnregister && step == "Disconnect") throw new IOException();
            if (!background || step != "SignOut") return Task.CompletedTask;
            signingOut.SetResult();
            return release.Task.WaitAsync(Limit);
        };
        await Assert.ThrowsExactlyAsync<CloudLoginRequiredException>(() =>
            background ? download(File, Stream.Null, None) : bridge.RefreshAsync(None));
        if (background)
        {
            await signingOut.Task.WaitAsync(Limit);
            Assert.AreEqual(0, events);
            release.SetResult();
            await notified.Task.WaitAsync(Limit);
        }
        Assert.AreEqual(background ? 1 : 0, events);
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.AreEqual(1, cloud.SignOutCount);
        Assert.IsFalse(cloud.Folders.ContainsKey(Account));
        await Assert.ThrowsAsync<OperationCanceledException>(() => download(File, Stream.Null, None));
        cloud.Before = null;
        if (failUnregister)
        {
            await bridge.SignInAsync(_ => Task.CompletedTask, None);
            CollectionAssert.AreEqual(new[] { true, true }, cloud.Disconnects);
            Assert.AreEqual(SignedIn, bridge.Status);
        }
    }

    [TestMethod]
    public async Task SimultaneousRefreshAndDownloadExpiryNotifyOnceEvenIfUnregisterFails()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        var listing = Signal();
        var releaseList = Signal();
        var notified = Signal();
        var events = 0;
        bridge.AuthorizationExpired += () =>
        {
            events++;
            notified.TrySetResult();
        };
        cloud.Before = async (step, _) =>
        {
            if (step == "List")
            {
                listing.SetResult();
                await releaseList.Task.WaitAsync(Limit);
            }
            if (step is "List" or "Download") throw new CloudLoginRequiredException();
            if (step == "Disconnect") throw new IOException();
        };
        var refresh = bridge.RefreshAsync(None);
        await listing.Task.WaitAsync(Limit);
        await Assert.ThrowsExactlyAsync<CloudLoginRequiredException>(() => cloud.Download!(File, Stream.Null, None));
        releaseList.SetResult();
        await Assert.ThrowsExactlyAsync<IOException>(() => refresh.WaitAsync(Limit));
        cloud.Before = null;
        await notified.Task.WaitAsync(Limit);
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.AreEqual(1, cloud.SignOutCount);
        Assert.AreEqual(1, events);
    }

    [TestMethod]
    [DataRow(Account)]
    [DataRow("offline/account-b")]
    public async Task ExpiredDownloadCannotCancelOrSignOutAnAlreadyQueuedLogin(string nextAccount)
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        var old = cloud.Download!;
        var listing = Signal();
        cloud.Before = (step, token) =>
        {
            if (step == "Download") throw new CloudLoginRequiredException();
            if (step != "List") return Task.CompletedTask;
            listing.SetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        var refresh = bridge.RefreshAsync(None);
        await listing.Task.WaitAsync(Limit);
        cloud.AccountId = nextAccount;
        var login = bridge.SignInAsync(_ => Task.CompletedTask, None);
        Assert.IsFalse(login.IsCompleted);
        await Assert.ThrowsExactlyAsync<CloudLoginRequiredException>(() => old(File, Stream.Null, None));
        await Assert.ThrowsAsync<OperationCanceledException>(() => refresh.WaitAsync(Limit));
        await login.WaitAsync(Limit);
        cloud.Before = null;
        await bridge.ConnectAsync(Parent, None).WaitAsync(Limit);
        await Assert.ThrowsAsync<OperationCanceledException>(() => old(File, Stream.Null, None));
        await cloud.Download!(File, Stream.Null, None);
        Assert.AreEqual(0, cloud.SignOutCount);
        Assert.AreEqual(nextAccount, cloud.ConnectedAccount);
        Assert.IsTrue(bridge.Status.IsConnected);
    }

    [TestMethod]
    public async Task ConcurrentCloseCancelsLoginAndDisposesBothAdaptersOnce()
    {
        var started = Signal();
        var cloud = new FakeCloud
        {
            Before = (step, token) =>
            {
                if (step != "SignIn") return Task.CompletedTask;
                started.SetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        var bridge = cloud.Open();
        var login = bridge.SignInAsync(_ => Task.CompletedTask, None);
        await started.Task.WaitAsync(Limit);
        await Task.WhenAll(bridge.DisposeAsync().AsTask(), bridge.DisposeAsync().AsTask()).WaitAsync(Limit);
        await Assert.ThrowsAsync<OperationCanceledException>(() => login);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => bridge.RestoreAsync(None));
        Assert.AreEqual(1, cloud.FilesDisposed);
        Assert.AreEqual(1, cloud.DriveDisposed);
        Assert.AreEqual(0, cloud.SignOutCount);
    }

    [TestMethod]
    public async Task OnlyTransientListErrorsRetryAndRefreshKeepsLastAppliedSnapshot()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        var lists = 0;
        cloud.Before = (step, _) => step == "List" && ++lists == 1 ? throw new TimeoutException() : Task.CompletedTask;
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        Assert.AreEqual(2, lists);
        var previous = bridge.Status;
        cloud.Children = _ => [];
        var applies = 0;
        cloud.Before = (step, _) => step == "Apply" && ++applies == 1 ? throw new IOException() : Task.CompletedTask;
        await Assert.ThrowsExactlyAsync<IOException>(() => bridge.RefreshAsync(None));
        Assert.AreEqual(previous, bridge.Status);
        Assert.AreEqual(1, applies);
        await bridge.RefreshAsync(None);
        Assert.AreEqual(0, bridge.Status.ItemCount);
        Assert.AreEqual(1, cloud.ConnectCount);
    }

    [TestMethod]
    public async Task ProtectedChildDirectoryAndFilesAreCountedWithoutPublishingAnEmptyFolder()
    {
        var cloud = new FakeCloud
        {
            Children = parent => parent switch
            {
                null => [File with { Id = "a", Name = "受保护", IsFolder = true },
                         File with { Id = "b", Name = "普通", IsFolder = true }],
                "a" => throw new CloudItemAccessException(),
                "b" => [File],
                _ => throw new AssertFailedException("遍历了未列出的目录。")
            },
            ProtectedCount = parent => parent == null ? 2 : 1
        };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        Assert.AreEqual(4, bridge.Status.ProtectedCount);
        Assert.AreEqual(4, cloud.AppliedProtectedCount);
        Assert.AreEqual(2, bridge.Status.ItemCount);
        CollectionAssert.AreEqual(new[] { "普通", @"普通\文件.txt" },
            cloud.Entries!.Select(entry => entry.RelativePath).ToArray());

        cloud.Children = _ => [File];
        cloud.ProtectedCount = _ => 0;
        await bridge.RefreshAsync(None);
        Assert.AreEqual(0, bridge.Status.ProtectedCount);
        Assert.AreEqual(0, cloud.AppliedProtectedCount);
        Assert.AreEqual(1, bridge.Status.ItemCount);
    }

    [TestMethod]
    public async Task LateProtectionIsCountedOnceAndClearsOnSuccessfulAccess()
    {
        var cloud = new FakeCloud { ProtectedCount = _ => 2 };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var initial = bridge.Status;
        var changes = new List<CloudBridgeStatus>();
        bridge.ItemAccessChanged += () => changes.Add(bridge.Status);
        cloud.Before = (step, _) => step == "Download" ? throw new CloudEncryptionException() : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudEncryptionException>(() => cloud.Download!(File, Stream.Null, None));
        cloud.Before = (step, _) => step == "Download" ? throw new CloudItemAccessException() : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudItemAccessException>(() => cloud.Download!(File, Stream.Null, None));
        Assert.AreEqual(initial with { ItemCount = 0, ProtectedCount = 3 }, changes.Single());
        cloud.Before = null;
        await cloud.Download!(File, Stream.Null, None);
        Assert.AreEqual(initial, bridge.Status);
        Assert.HasCount(2, changes);
        Assert.AreEqual(initial, changes.Last());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LateDenialFromAnOlderSnapshotCannotChangeRefreshedAccess(bool root)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var started = Signal();
        var release = Signal();
        cloud.Before = async (step, token) =>
        {
            if (step != "Download") return;
            started.SetResult();
            await release.Task.WaitAsync(Limit, token);
            if (root) throw new CloudEncryptionException(isRoot: true);
            throw new CloudItemAccessException();
        };
        var download = cloud.Download!(File, Stream.Null, None);
        await started.Task.WaitAsync(Limit);
        var previous = bridge.Status;
        await bridge.RefreshAsync(None);
        release.SetResult();
        if (root) await Assert.ThrowsAsync<CloudEncryptionException>(() => download);
        else await Assert.ThrowsAsync<CloudItemAccessException>(() => download);
        Assert.AreEqual(previous, bridge.Status);
    }

    [TestMethod]
    public async Task DownloadRootDenialPausesTheSnapshotUntilRefreshHasApplied()
    {
        var cloud = new FakeCloud { ProtectedCount = _ => 2 };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var previous = bridge.Status;
        var changes = new List<CloudBridgeStatus>();
        bridge.ItemAccessChanged += () => changes.Add(bridge.Status);
        Task Download() => cloud.Download!(File, Stream.Null, None);

        cloud.Before = (step, _) => step == "Download"
            ? throw new CloudEncryptionException(isUnconfirmed: true, isRoot: true) : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudEncryptionException>(Download);
        Assert.AreEqual(previous, bridge.Status);
        Assert.IsEmpty(changes);

        cloud.Before = (step, _) => step == "Download"
            ? throw new CloudEncryptionException(isRoot: true) : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudEncryptionException>(Download);
        var blocked = previous with { IsRootProtected = true };
        Assert.AreEqual(blocked, changes.Single());
        await bridge.OpenFolderAsync(None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.RecheckRootAsync(None));

        cloud.Before = (step, _) => step == "Apply" ? throw new IOException() : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => bridge.RefreshAsync(None));
        Assert.AreEqual(blocked, bridge.Status);
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(Download);
        Assert.IsTrue(error.IsRoot);
        Assert.AreEqual(2, cloud.DownloadCount);
        Assert.HasCount(1, changes);

        cloud.Before = null;
        await bridge.RefreshAsync(None);
        Assert.AreEqual(previous, bridge.Status);
        await Download();
        Assert.AreEqual(3, cloud.DownloadCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisconnectedProtectedRootCanBeRecheckedWithoutChangingTheFolder(bool restore)
    {
        var cloud = new FakeCloud();
        if (restore) cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.Open();
        cloud.Children = _ => throw new CloudEncryptionException(isRoot: true);
        if (restore) await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.RestoreAsync(None));
        else
        {
            await bridge.RestoreAsync(None);
            await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.ConnectAsync(Parent, None));
        }
        var blocked = SignedIn with { IsRootProtected = true };
        Assert.AreEqual(blocked, bridge.Status);
        await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.RecheckRootAsync(None));
        cloud.Children = _ => throw new CloudEncryptionException(isUnconfirmed: true, isRoot: true);
        await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.RecheckRootAsync(None));
        Assert.AreEqual(blocked, bridge.Status);

        using var stop = new CancellationTokenSource();
        cloud.Children = _ =>
        {
            stop.Cancel();
            return [];
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => bridge.RecheckRootAsync(stop.Token));
        Assert.AreEqual(blocked, bridge.Status);
        cloud.Children = _ => [File];
        await bridge.RecheckRootAsync(None);
        Assert.AreEqual(SignedIn, bridge.Status);
        Assert.AreEqual(1, cloud.ConnectCount);
        Assert.AreEqual(0, cloud.SaveCount);
        Assert.AreEqual(restore, cloud.Folders.ContainsKey(Account));
        await bridge.ConnectAsync(Parent, None);
        Assert.IsTrue(bridge.Status.IsConnected);
    }

    [TestMethod]
    public async Task FailedRootVerificationDoesNotCarryOverToTheNextSignIn()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        cloud.Before = (step, _) => step == "SignIn"
            ? throw new CloudEncryptionException(isRoot: true) : Task.CompletedTask;
        Task SignIn() => bridge.SignInAsync(_ => Task.CompletedTask, None);
        await Assert.ThrowsAsync<CloudEncryptionException>(SignIn);
        Assert.AreEqual(SignedOut with { IsRootProtected = true }, bridge.Status);
        cloud.Before = null;
        await SignIn();
        Assert.AreEqual(SignedIn, bridge.Status);
    }

    [TestMethod]
    public async Task ProtectedRootBlocksOldDownloadsUntilACompleteRefreshSucceeds()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var started = Signal();
        var release = Signal();
        cloud.Before = async (step, token) =>
        {
            if (step != "Download") return;
            started.SetResult();
            await release.Task.WaitAsync(Limit, token);
        };
        var download = cloud.Download!(File, Stream.Null, None);
        await started.Task.WaitAsync(Limit);
        cloud.Children = _ => throw new CloudEncryptionException(isRoot: true);
        await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.RefreshAsync(None));
        release.SetResult();
        await Assert.ThrowsAsync<CloudEncryptionException>(() => download);
        cloud.Before = null;
        await Assert.ThrowsAsync<CloudEncryptionException>(() => cloud.Download!(File, Stream.Null, None));
        Assert.AreEqual(1, cloud.DownloadCount);
        cloud.Children = _ => [File];
        await bridge.RefreshAsync(None);
        await cloud.Download!(File, Stream.Null, None);
        Assert.AreEqual(2, cloud.DownloadCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProtectedRootOrUnconfirmedChildStatusCannotReplaceAnAppliedSnapshot(bool child)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var previous = bridge.Status;
        var entries = cloud.Entries;
        cloud.Children = id => child && id == null ? [File with { IsFolder = true }] :
            throw new CloudEncryptionException(isUnconfirmed: child, isRoot: !child);
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => bridge.RefreshAsync(None));
        Assert.AreEqual(child, error.IsUnconfirmed);
        Assert.AreEqual(previous with { IsRootProtected = !child }, bridge.Status);
        Assert.AreSame(entries, cloud.Entries);
        Assert.AreEqual(0, cloud.SignOutCount);
    }

    [TestMethod]
    [DataRow(@"relative\parent")]
    [DataRow(@"X:folder")]
    [DataRow(@"\\server\share")]
    [DataRow(@"\\?\X:\dir")]
    [DataRow(@"X:\parent\..\other")]
    [DataRow(@"X:\文件:流")]
    [DataRow(@"X:\NUL")]
    public async Task RejectsAmbiguousParentsBeforeRegistration(string folder)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await Assert.ThrowsAsync<ArgumentException>(() => bridge.ConnectAsync(folder, None));
        Assert.AreEqual(0, cloud.ConnectCount);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("../file")]
    [DataRow(@"a\b")]
    [DataRow(@"C:\escape")]
    [DataRow("a:stream")]
    [DataRow("nul.txt")]
    [DataRow("CON .log")]
    [DataRow("com¹.bin")]
    [DataRow("LPT9")]
    [DataRow("CONOUT$")]
    [DataRow("name.")]
    [DataRow("name ")]
    [DataRow("a\u202Eexe")]
    [DataRow("x?")]
    public async Task InvalidChildPreventsPartialSnapshot(string name)
    {
        var cloud = new FakeCloud
        {
            Children = id => id == null ? [File with { Id = "folder", IsFolder = true }] : [File with { Name = name }]
        };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => bridge.ConnectAsync(Parent, None));
        Assert.IsNull(cloud.Entries);
    }

    [TestMethod]
    public async Task StableCaseInsensitiveCollisionsRespectOriginalNamesExtensionsAndFolderPaths()
    {
        var longName = new string('文', 246) + "😀abc.txt";
        CloudItem[] root =
        [
            File with { Id = "B", Name = "目录", IsFolder = true },
            File with { Id = "A", Name = "目录" },
            File with { Id = "C", Name = "目录 (1)" },
            File with { Id = "D", Name = "图.jpg" },
            File with { Id = "E", Name = "图.JPG" },
            File with { Id = "F", Name = longName },
            File with { Id = "G", Name = longName }
        ];
        var cloud = new FakeCloud { Children = id => id == null ? root : [File] };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var entries = cloud.Entries!.ToArray();
        Assert.AreEqual(8, entries.Length);
        var paths = entries.ToDictionary(entry => entry.Item.Id, entry => entry.RelativePath);
        Assert.AreEqual(@"目录 (2)\文件.txt", paths["file"]);
        Assert.AreEqual("图 (1).JPG", paths["E"]);
        Assert.AreEqual(new string('文', 246) + " (1).txt", paths["G"]);
        Assert.AreEqual(paths.Count, paths.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Array.Reverse(root);
        await bridge.RefreshAsync(None);
        CollectionAssert.AreEqual(entries, cloud.Entries!.ToArray());
    }

    [TestMethod]
    public async Task DeepSynchronousTreeUsesParentFirstOrderingAndRejectsCycles()
    {
        const int depth = 2048;
        var cloud = new FakeCloud
        {
            Children = id =>
            {
                var level = id == null ? 0 : int.Parse(id);
                return level == depth ? [File] : [File with { Id = (level + 1).ToString(), Name = "层", IsFolder = true }];
            }
        };
        await using var bridge = cloud.Open();
        await bridge.RestoreAsync(None);
        await bridge.ConnectAsync(Parent, None);
        var snapshot = cloud.Entries!;
        Assert.AreEqual(depth + 1, snapshot.Count);
        Assert.AreEqual(string.Concat(Enumerable.Repeat(@"层\", depth)) + File.Name, snapshot[^1].RelativePath);
        cloud.Children = _ => [File with { IsFolder = true }];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => bridge.RefreshAsync(None));
        Assert.AreSame(snapshot, cloud.Entries);
        Assert.AreEqual(depth + 1, bridge.Status.ItemCount);
    }

    private sealed partial class FakeCloud : ICloudLocationStore
    {
        internal string? AccountId = Account;
        internal string? ConnectedAccount;
        internal readonly Dictionary<string, string> Folders = [];
        internal readonly List<bool> Disconnects = [];
        internal Func<string, CancellationToken, Task>? Before;
        internal Func<string?, IReadOnlyList<CloudItem>> Children = _ => [File];
        internal Func<string?, int> ProtectedCount = _ => 0;
        internal int AppliedProtectedCount;
        internal Func<CloudItem, Stream, CancellationToken, Task>? Download;
        internal IReadOnlyList<CloudEntry>? Entries;
        internal int LoadCount, SaveCount, ConnectCount, RollbackCount, SignOutCount, DownloadCount, DriveDisposed, FilesDisposed;

        internal CloudBridge Open() => new(new Drive(this), new Files(this), this);

        private Task StepAsync(string step, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Before?.Invoke(step, token) ?? Task.CompletedTask;
        }

        public Task<string?> LoadAsync(string accountId, CancellationToken cancellationToken)
        {
            LoadCount++;
            return Task.FromResult(Folders.GetValueOrDefault(accountId));
        }

        public async Task SaveAsync(string accountId, string? folder, CancellationToken cancellationToken)
        {
            await StepAsync("Save", cancellationToken);
            SaveCount++;
            if (folder == null) Folders.Remove(accountId);
            else Folders[accountId] = folder;
        }

        private class Drive(FakeCloud cloud) : ICloudDrive
        {
            public Task<string?> RestoreAsync(CancellationToken cancellationToken) => Task.FromResult(cloud.AccountId);

            public async Task<string> SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken)
            {
                await cloud.StepAsync("SignIn", cancellationToken);
                await showQrCode(new byte[] { 1 });
                return cloud.AccountId!;
            }

            public Task SignOutAsync(CancellationToken cancellationToken)
            {
                cloud.SignOutCount++;
                return cloud.StepAsync("SignOut", cancellationToken);
            }

            public async Task<CloudDirectoryListing> ListAsync(string? parentId, CancellationToken cancellationToken)
            {
                await cloud.StepAsync("List", cancellationToken);
                return new CloudDirectoryListing(cloud.Children(parentId), cloud.ProtectedCount(parentId));
            }

            public Task DownloadAsync(CloudItem item, Stream destination, CancellationToken cancellationToken)
            {
                cloud.DownloadCount++;
                return cloud.StepAsync("Download", cancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                cloud.DriveDisposed++;
                return ValueTask.CompletedTask;
            }
        }

        private sealed class Files(FakeCloud cloud) : ICloudFiles
        {
            public Task ConnectAsync(string rootPath, string accountId,
                Func<CloudItem, Stream, CancellationToken, Task> download, CancellationToken cancellationToken)
            {
                cloud.ConnectedAccount = accountId;
                cloud.Download = download;
                cloud.ConnectCount++;
                return cloud.StepAsync("Connect", cancellationToken);
            }

            public async Task ApplyAsync(CloudSnapshot snapshot, CancellationToken cancellationToken)
            {
                await cloud.StepAsync("Apply", cancellationToken);
                cloud.Entries = snapshot.Entries;
                cloud.AppliedProtectedCount = snapshot.ProtectedCount;
            }

            public Task OpenFolderAsync(CancellationToken cancellationToken) =>
                cloud.StepAsync("Open", cancellationToken);

            public Task RollbackAsync(CancellationToken cancellationToken)
            {
                cloud.RollbackCount++;
                return cloud.StepAsync("Rollback", cancellationToken);
            }

            public Task DisconnectAsync(bool unregister, CancellationToken cancellationToken)
            {
                cloud.Disconnects.Add(unregister);
                return cloud.StepAsync("Disconnect", cancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                cloud.FilesDisposed++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
