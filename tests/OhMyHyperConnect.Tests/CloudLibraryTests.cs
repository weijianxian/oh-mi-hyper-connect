using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

public sealed partial class CloudBridgeTests
{
    private static async Task<CloudServiceItem> ListItemAsync(CloudLibrary library, CloudService service) =>
        (await library.ListAsync(service, null, null, None)).Items.Single();

    [TestMethod]
    public async Task LibraryBrowsesOnePageAtATimeWithoutConnectingASyncRoot()
    {
        var cloud = new FakeCloud { AccountId = null };
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        Assert.IsNull(bridge.Library);
        cloud.AccountId = Account;
        await bridge.SignInAsync(_ => Task.CompletedTask, None);
        var library = bridge.Library;
        Assert.IsNotNull(library);
        Assert.IsEmpty(cloud.Pages);

        var steps = new List<string>();
        cloud.Before = (step, _) =>
        {
            if (step != "ListService") steps.Add(step);
            return Task.CompletedTask;
        };
        var album = await ListItemAsync(library, CloudService.Albums);
        cloud.Page = new([new("42", "照片")], "next", 2);
        var first = await library.ListAsync(CloudService.Gallery, album.Id, null, None);
        Assert.AreEqual(2, first.ProtectedCount);
        Assert.AreEqual("next", first.NextPage);
        Assert.HasCount(2, cloud.Pages);
        cloud.Page = new([]);
        var last = await library.ListAsync(CloudService.Gallery, album.Id, first.NextPage, None);
        Assert.IsNull(last.NextPage);
        cloud.Page = null;
        var recording = await ListItemAsync(library, CloudService.Recordings);
        var note = await ListItemAsync(library, CloudService.Notes);
        CollectionAssert.AreEqual(new (CloudService, string?, string?)[]
        {
            (CloudService.Albums, null, null),
            (CloudService.Gallery, album.Id, null),
            (CloudService.Gallery, album.Id, "next"),
            (CloudService.Recordings, null, null),
            (CloudService.Notes, null, null)
        }, cloud.Pages);
        Assert.IsEmpty(steps);

        var photo = first.Items.Single();
        await library.GetThumbnailAsync(album, false, None);
        await library.GetThumbnailAsync(photo, true, None);
        await library.DownloadAsync(photo, Stream.Null, None);
        await library.DownloadAsync(recording, Stream.Null, None);
        Assert.AreEqual(note.Name, await library.ReadNoteAsync(note, None));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => library.ReadNoteAsync(photo, None));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => library.GetThumbnailAsync(note, false, None));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => library.DownloadAsync(album, Stream.Null, None));
        CollectionAssert.AreEqual(new[] { "Thumbnail", "Preview", "DownloadGallery", "DownloadRecording", "ReadNote" }, steps);
        Assert.AreEqual(SignedIn, bridge.Status);
        Assert.AreEqual(0, cloud.ConnectCount);
        Assert.AreEqual(0, cloud.SaveCount);
    }

    [TestMethod]
    [DataRow(null, "")]
    [DataRow("cursor", "  ")]
    [DataRow("cursor", "cursor")]
    public async Task LibraryRejectsBlankOrRepeatedCursorsBeforeAcceptingItems(string? page, string next)
    {
        var item = new CloudServiceItem("42", "笔记");
        var cloud = new FakeCloud { Page = new([item], next) };
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => library.ListAsync(CloudService.Notes, null, page, None));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => library.ReadNoteAsync(item, None));
        Assert.AreEqual(page, cloud.Pages.Single().Page);
        Assert.AreEqual(SignedIn, bridge.Status);
    }

    [TestMethod]
    public async Task LibraryLimitsSmallThumbnailsAndCancelsQueuedRequestsBeforeDispatch()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        var photo = await ListItemAsync(library, CloudService.Gallery);
        var full = Signal();
        var release = Signal();
        var calls = 0;
        cloud.Before = (step, token) =>
        {
            if (step != "Thumbnail") return Task.CompletedTask;
            if (Interlocked.Increment(ref calls) == 4) full.SetResult();
            return release.Task.WaitAsync(Limit, token);
        };

        var active = Enumerable.Range(0, 4).Select(_ => library.GetThumbnailAsync(photo, false, None)).ToArray();
        await full.Task.WaitAsync(Limit);
        using var cancel = new CancellationTokenSource();
        var queued = library.GetThumbnailAsync(photo, false, cancel.Token);
        var next = library.GetThumbnailAsync(photo, false, None);
        try
        {
            await library.GetThumbnailAsync(photo, true, None).WaitAsync(Limit);
            Assert.IsFalse(queued.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Limit));
            Assert.IsFalse(next.IsCompleted);
            Assert.AreEqual(4, calls);
        }
        finally
        {
            release.SetResult();
        }
        await Task.WhenAll(active.Append(next)).WaitAsync(Limit);
        Assert.AreEqual(5, calls);
    }

    [TestMethod]
    [DataRow("SignOut")]
    [DataRow("SignIn")]
    [DataRow("Dispose")]
    public async Task LibraryCancelsAndDrainsEveryReadBeforeChangingAuthorization(string action)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        var note = await ListItemAsync(library, CloudService.Notes);
        var recording = await ListItemAsync(library, CloudService.Recordings);
        var photo = await ListItemAsync(library, CloudService.Gallery);
        var text = new DelayedRead();
        var audio = new DelayedRead();
        var thumbnail = new DelayedRead();
        var listing = new DelayedRead();
        cloud.Before = (step, token) => step switch
        {
            "ReadNote" => text.WaitAsync(token),
            "DownloadRecording" => audio.WaitAsync(token),
            "Thumbnail" => thumbnail.WaitAsync(token),
            "ListService" => listing.WaitAsync(token),
            _ => Task.CompletedTask
        };
        var pending = new (DelayedRead Gate, Task Request)[]
        {
            (text, library.ReadNoteAsync(note, None)),
            (thumbnail, library.GetThumbnailAsync(photo, false, None)),
            (listing, library.ListAsync(CloudService.Albums, null, null, None)),
            (audio, library.DownloadAsync(recording, Stream.Null, None))
        };
        await Task.WhenAll(pending.Select(p => p.Gate.Started.Task)).WaitAsync(Limit);
        var qrShown = Signal();
        var change = action switch
        {
            "SignOut" => bridge.SignOutAsync(None),
            "SignIn" => bridge.SignInAsync(_ => { qrShown.SetResult(); return Task.CompletedTask; }, None),
            _ => bridge.DisposeAsync().AsTask()
        };
        try
        {
            await Task.WhenAll(pending.Select(p => p.Gate.Cancelled.Task)).WaitAsync(Limit);
            Assert.IsTrue(library.Lifetime.IsCancellationRequested);
            await Assert.ThrowsAsync<OperationCanceledException>(() => library.ListAsync(CloudService.Notes, null, null, None));
            foreach (var (gate, request) in pending)
            {
                Assert.IsFalse(change.IsCompleted);
                Assert.IsFalse(qrShown.Task.IsCompleted);
                Assert.AreEqual(0, cloud.SignOutCount);
                Assert.AreEqual(0, cloud.DriveDisposed);
                gate.Release.SetResult();
                await Assert.ThrowsAsync<OperationCanceledException>(() => request.WaitAsync(Limit));
            }
        }
        finally
        {
            foreach (var (gate, _) in pending) gate.Release.TrySetResult();
        }
        await change.WaitAsync(Limit);
        Assert.AreEqual(action == "SignIn", qrShown.Task.IsCompleted);
        Assert.AreEqual(action == "SignOut" ? 1 : 0, cloud.SignOutCount);
        Assert.AreEqual(action == "Dispose" ? 1 : 0, cloud.DriveDisposed);
        Assert.AreEqual(action == "SignIn" ? SignedIn : SignedOut, bridge.Status);
        if (action == "SignIn") Assert.IsNotNull(bridge.Library);
        else Assert.IsNull(bridge.Library);
    }

    [TestMethod]
    [DataRow(Account)]
    [DataRow("offline/account-b")]
    public async Task LibraryRejectsOldItemsEvenWhenTheNewSessionListsAnIdenticalRecord(string nextAccount)
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var old = bridge.Library!;
        var previous = await ListItemAsync(old, CloudService.Notes);
        cloud.AccountId = nextAccount;
        await bridge.SignInAsync(_ => Task.CompletedTask, None);
        var current = bridge.Library!;
        var note = await ListItemAsync(current, CloudService.Notes);
        Assert.AreEqual(previous, note);
        Assert.AreNotSame(previous, note);
        await Assert.ThrowsAsync<OperationCanceledException>(() => old.ReadNoteAsync(previous, None));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => current.ReadNoteAsync(previous, None));
        Assert.AreEqual(note.Name, await current.ReadNoteAsync(note, None));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LibraryItemDenialPreservesLoginButExpiredCredentialsSignOutTheBridge(bool connected)
    {
        var cloud = new FakeCloud();
        if (connected) cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var status = bridge.Status;
        var library = bridge.Library!;
        var note = await ListItemAsync(library, CloudService.Notes);
        var notified = Signal();
        bridge.AuthorizationExpired += () => notified.TrySetResult();
        cloud.Before = (step, _) => step == "ReadNote" ? throw new CloudItemAccessException() : Task.CompletedTask;
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() => library.ReadNoteAsync(note, None));
        Assert.AreEqual(status, bridge.Status);
        Assert.AreSame(library, bridge.Library);
        Assert.IsFalse(library.Lifetime.IsCancellationRequested);
        Assert.IsFalse(notified.Task.IsCompleted);
        Assert.AreEqual(0, cloud.SignOutCount);
        cloud.Before = null;
        Assert.AreEqual(note.Name, await library.ReadNoteAsync(note, None));

        cloud.Before = (step, _) => step == "ReadNote" ? throw new CloudLoginRequiredException() : Task.CompletedTask;
        await Assert.ThrowsExactlyAsync<CloudLoginRequiredException>(() => library.ReadNoteAsync(note, None));
        await notified.Task.WaitAsync(Limit);
        Assert.AreEqual(SignedOut, bridge.Status);
        Assert.IsNull(bridge.Library);
        Assert.IsTrue(library.Lifetime.IsCancellationRequested);
        Assert.AreEqual(1, cloud.SignOutCount);
        Assert.IsFalse(cloud.Folders.ContainsKey(Account));
        CollectionAssert.AreEqual(connected ? new[] { true } : Array.Empty<bool>(), cloud.Disconnects);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LibraryRootCheckPausesOnlyTheDriveAndPreservesItemCounts(bool connected)
    {
        var cloud = new FakeCloud();
        if (connected) cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        var recording = await ListItemAsync(library, CloudService.Recordings);
        Task DownloadRecording() => library.DownloadAsync(recording, Stream.Null, None);
        if (connected)
        {
            cloud.Before = (step, _) => step == "Download" ? throw new CloudItemAccessException() : Task.CompletedTask;
            await Assert.ThrowsAsync<CloudItemAccessException>(() => cloud.Download!(File, Stream.Null, None));
        }
        var before = bridge.Status;
        var changes = new List<CloudBridgeStatus>();
        bridge.ItemAccessChanged += () => changes.Add(bridge.Status);

        cloud.Before = (step, _) => step == "DownloadRecording"
            ? throw new CloudEncryptionException(isRoot: true, isUnconfirmed: true) : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudEncryptionException>(DownloadRecording);
        Assert.AreEqual(before, bridge.Status);
        cloud.Before = (step, _) => step == "DownloadRecording"
            ? throw new CloudEncryptionException(isRoot: true) : Task.CompletedTask;
        await Assert.ThrowsAsync<CloudEncryptionException>(DownloadRecording);
        Assert.AreEqual(before with { IsRootProtected = true }, bridge.Status);
        Assert.AreEqual(bridge.Status, changes.Single());
        Assert.AreSame(library, bridge.Library);

        cloud.Before = null;
        var note = await ListItemAsync(library, CloudService.Notes);
        Assert.AreEqual(note.Name, await library.ReadNoteAsync(note, None));
        if (connected)
        {
            await Assert.ThrowsAsync<CloudEncryptionException>(() => cloud.Download!(File, Stream.Null, None));
            Assert.AreEqual(1, cloud.DownloadCount);
            await bridge.RefreshAsync(None);
            await cloud.Download!(File, Stream.Null, None);
        }
        else await bridge.RecheckRootAsync(None);
        Assert.IsFalse(bridge.Status.IsRootProtected);
        Assert.AreEqual(0, cloud.SignOutCount);
    }

    [TestMethod]
    public async Task LibraryRootCheckStartedBeforeRefreshCannotPauseANewerSnapshot()
    {
        var cloud = new FakeCloud();
        cloud.Folders.Add(Account, Parent);
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        var note = await ListItemAsync(library, CloudService.Notes);
        var delayed = new DelayedRead();
        cloud.Before = async (step, token) =>
        {
            if (step != "ReadNote") return;
            await delayed.WaitAsync(token);
            throw new CloudEncryptionException(isRoot: true);
        };
        var read = library.ReadNoteAsync(note, None);
        await delayed.Started.Task.WaitAsync(Limit);
        await bridge.RefreshAsync(None);
        var refreshed = bridge.Status;
        delayed.Release.SetResult();
        await Assert.ThrowsAsync<CloudEncryptionException>(() => read.WaitAsync(Limit));
        Assert.AreEqual(refreshed, bridge.Status);
        await cloud.Download!(File, Stream.Null, None);
    }

    [TestMethod]
    public async Task LibraryDiscardsLateResultsAfterCallerCancellationAndKeepsTheSessionUsable()
    {
        var cloud = new FakeCloud();
        await using var bridge = cloud.OpenWithServices();
        await bridge.RestoreAsync(None);
        var library = bridge.Library!;
        var note = await ListItemAsync(library, CloudService.Notes);
        var delayed = new DelayedRead();
        cloud.Before = (step, token) => step == "ReadNote" ? delayed.WaitAsync(token) : Task.CompletedTask;
        using var cancel = new CancellationTokenSource();
        var read = library.ReadNoteAsync(note, cancel.Token);
        await delayed.Started.Task.WaitAsync(Limit);
        cancel.Cancel();
        delayed.Release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(Limit));
        Assert.IsTrue(delayed.Cancelled.Task.IsCompleted);
        Assert.IsFalse(library.Lifetime.IsCancellationRequested);
        cloud.Before = null;
        Assert.AreEqual(note.Name, await library.ReadNoteAsync(note, None));
    }

    // 模拟适配器已观察到取消，但仍要等底层读取结束才返回成功结果。
    private sealed class DelayedRead
    {
        internal readonly TaskCompletionSource Started = Signal();
        internal readonly TaskCompletionSource Cancelled = Signal();
        internal readonly TaskCompletionSource Release = Signal();

        internal async Task WaitAsync(CancellationToken token)
        {
            using var registration = token.Register(() => Cancelled.TrySetResult());
            Started.SetResult();
            await Release.Task.WaitAsync(Limit);
        }
    }

    private sealed partial class FakeCloud
    {
        internal readonly List<(CloudService Service, string? AlbumId, string? Page)> Pages = [];
        internal CloudServicePage? Page;

        internal CloudBridge OpenWithServices() => new(new ServiceDrive(this), new Files(this), this);

        private sealed class ServiceDrive(FakeCloud cloud) : Drive(cloud), ICloudServices
        {
            private readonly FakeCloud _cloud = cloud;

            private async Task<CloudServicePage> ListServiceAsync(CloudService service, string? albumId, string? page,
                CancellationToken token)
            {
                await _cloud.StepAsync("ListService", token);
                _cloud.Pages.Add((service, albumId, page));
                return _cloud.Page ?? new CloudServicePage([new("42", service.ToString())]);
            }

            public Task<CloudServicePage> ListGalleryAsync(bool albums, string? albumId, string? page, CancellationToken token) =>
                ListServiceAsync(albums ? CloudService.Albums : CloudService.Gallery, albumId, page, token);

            public Task<CloudServicePage> ListRecordingsAsync(string? page, CancellationToken token) =>
                ListServiceAsync(CloudService.Recordings, null, page, token);

            public Task<CloudServicePage> ListNotesAsync(string? page, CancellationToken token) =>
                ListServiceAsync(CloudService.Notes, null, page, token);

            public async Task<byte[]?> GetThumbnailAsync(CloudServiceItem item, bool large, CancellationToken token)
            {
                await _cloud.StepAsync(large ? "Preview" : "Thumbnail", token);
                return [1];
            }

            public async Task<string> ReadNoteAsync(CloudServiceItem item, CancellationToken token)
            {
                await _cloud.StepAsync("ReadNote", token);
                return item.Name;
            }

            public Task DownloadGalleryAsync(CloudServiceItem item, Stream destination, CancellationToken token) =>
                _cloud.StepAsync("DownloadGallery", token);

            public Task DownloadRecordingAsync(CloudServiceItem item, Stream destination, CancellationToken token) =>
                _cloud.StepAsync("DownloadRecording", token);
        }
    }
}
