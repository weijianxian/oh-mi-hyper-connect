using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class CloudFilesTests
{
    private static readonly byte[] Root = CloudFilesSnapshot.RootIdentity(@"D:\test", "test-a", "test-user");
    private static readonly CloudRequest Request = new(77, 81, 90);
    private static readonly CloudItem Item = new("123", "a.txt", false, 3, null, null, "1");

    [TestMethod]
    public void X64LayoutsMatchWindowsSdk()
    {
        Assert.AreEqual(8, IntPtr.Size);
        Assert.AreEqual(48, Marshal.SizeOf<Metadata>());
        Assert.AreEqual(88, Marshal.SizeOf<Placeholder>());
        Assert.AreEqual(152, Marshal.SizeOf<CallbackInfo>());
        Assert.AreEqual(16, Marshal.SizeOf<CallbackRegistration>());
        Assert.AreEqual(48, Marshal.SizeOf<Operation>());
        Assert.AreEqual(40, Marshal.SizeOf<TransferData>());
        Assert.AreEqual(144, Marshal.OffsetOf<CallbackInfo>("Request").ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<CallbackRange>("Offset").ToInt32());
        Assert.AreEqual(1056, Marshal.OffsetOf<RootInfo>("Identity").ToInt32());
        Assert.AreEqual(60, Marshal.OffsetOf<PlaceholderInfo>("Identity").ToInt32());
        Assert.AreEqual(52, Marshal.SizeOf<HandleInfo>());
    }

    [TestMethod]
    public void RejectsUntrustedNamesAndDuplicatePaths()
    {
        foreach (var path in new[] { @"..\other", @"C:\other", @"\\host\share", @"\root", "a:b", "a.", "COM¹.dat",
                     @"dir\\file", @"dir\..\file", @"dir\NUL", @"dir\file " })
            Assert.Throws<InvalidDataException>(() => Snapshot(Item, path));
        Assert.Throws<InvalidDataException>(() =>
            new CloudFilesSnapshot(Root, new([new("a", Item), new("A", Item)]), default));
        Assert.Throws<ArgumentException>(() => CloudFilesSnapshot.NormalizeRoot(@"D:\"));
        Assert.Throws<ArgumentException>(() => CloudFilesSnapshot.NormalizeRoot(@"\\server\folder"));
        Assert.Throws<InvalidDataException>(() => CloudFilesSnapshot.NormalizeRoot(@"D:\a\..\b"));
        Assert.AreEqual(@"D:\test", CloudFilesSnapshot.NormalizeRoot(@"D:\test\"));
        Assert.IsEmpty(new CloudFilesSnapshot(Root, new([]), default).ByPath);
    }

    [TestMethod]
    public void ExistingContentCannotBeReplacedAndOnlyOnlineVersionsCanChange()
    {
        var entry = Snapshot(Item);
        Assert.IsFalse(CloudFilesSnapshot.NeedsUpdate(entry, entry.Identity, Item.Size, Item.Size, 1));
        var next = Snapshot(Item with { Revision = "2" });
        Assert.IsTrue(CloudFilesSnapshot.NeedsUpdate(next, entry.Identity, Item.Size, 0, 0));
        Assert.Throws<IOException>(() => CloudFilesSnapshot.NeedsUpdate(next, entry.Identity, Item.Size, 1, 0));
        Assert.Throws<IOException>(() => CloudFilesSnapshot.NeedsUpdate(next, entry.Identity, Item.Size, 0, 1));
        Assert.Throws<IOException>(() => CloudFilesSnapshot.NeedsUpdate(entry, entry.Identity, 8, 0, 0));
        Assert.Throws<IOException>(() => CloudFilesSnapshot.NeedsUpdate(entry, [], Item.Size, 0, 0));
        var replacement = Snapshot(Item with { Id = "456" });
        Assert.Throws<IOException>(() => CloudFilesSnapshot.NeedsUpdate(replacement, entry.Identity, 3, 0, 0));
    }

    [TestMethod]
    public void RemoteRemovalOnlyAppliesToUnmodifiedOnlinePlaceholdersAtTheRecordedPath()
    {
        var entry = Snapshot(Item);
        var info = new PlaceholderInfo { InSync = 1 };
        bool Allowed() => CloudFilesSnapshot.CanRemove(entry.Path, false, entry.Identity, info, false);
        Assert.IsTrue(Allowed());
        Assert.IsFalse(CloudFilesSnapshot.CanRemove("moved.txt", false, entry.Identity, info, false));
        Assert.IsFalse(CloudFilesSnapshot.CanRemove(entry.Path, true, entry.Identity, info, false));
        Assert.IsFalse(CloudFilesSnapshot.CanRemove(entry.Path, false, entry.Identity, info, true));
        info.OnDiskSize = 1;
        Assert.IsFalse(Allowed());
        info.OnDiskSize = 0;
        info.PinState = 1;
        Assert.IsFalse(Allowed());
        info.PinState = 0;
        info.ModifiedSize = 1;
        Assert.IsFalse(Allowed());
        info.ModifiedSize = 0;
        info.InSync = 0;
        Assert.IsFalse(Allowed());
        Assert.IsTrue(CloudFilesRoot.IsThumbnail(@"dir\THUMBS.db", FileAttributes.Hidden));
        Assert.IsFalse(CloudFilesRoot.IsThumbnail("Thumbs.db", FileAttributes.Directory));
        Assert.IsFalse(CloudFilesRoot.IsThumbnail("Thumbs.db", FileAttributes.ReparsePoint));
        Assert.IsFalse(CloudFilesRoot.IsThumbnail("myThumbs.db", FileAttributes.Normal));
    }

    [TestMethod]
    public void PartialSnapshotPreservesMissingItemsOnlyAtTheirOriginalRootPathAndType()
    {
        var folder = Item with { Id = "folder", Name = "docs", IsFolder = true, Size = 0 };
        var previous = new CloudFilesSnapshot(Root, new([new("docs", folder), new(@"docs\a.txt", Item)]), default);
        var directory = previous.Children.Single();
        var file = directory.Children.Single();
        var partial = new CloudFilesSnapshot(Root, new([], ProtectedCount: 1), default);
        Assert.IsTrue(partial.PreserveMissing(directory.Path, true, directory.Identity));
        Assert.IsTrue(partial.PreserveMissing(file.Path, false, file.Identity));

        var receipt = new CloudFilesReceipt(7);
        receipt.Record(1, file.Path, false, file.Identity);
        Assert.IsTrue(partial.PreserveMissing(file.Path, false, receipt.Require(1, file.Path, false).Identity));
        Assert.Throws<CloudFolderException>(() => receipt.Require(2, file.Path, false));
        Assert.Throws<CloudFolderException>(() => partial.PreserveMissing("moved.txt", false, file.Identity));
        Assert.Throws<CloudFolderException>(() => partial.PreserveMissing(file.Path, true, file.Identity));
        var other = CloudFilesSnapshot.RootIdentity(@"D:\test", "test-b", "test-user");
        var foreign = new CloudFilesSnapshot(other, new([], ProtectedCount: 1), default);
        Assert.Throws<CloudFolderException>(() => foreign.PreserveMissing(file.Path, false, file.Identity));
        Assert.IsEmpty(partial.ByPath);
        Assert.IsEmpty(partial.Removed);

        var complete = new CloudFilesSnapshot(Root, new([]), default);
        Assert.IsFalse(complete.PreserveMissing(file.Path, false, file.Identity));
    }

    [TestMethod]
    public async Task ReceiptIsIsolatedAndCancellationDoesNotChangeIt()
    {
        var directory = Directory.CreateTempSubdirectory("omhc-test-receipt-");
        var store = CloudFilesReceipt.Store(directory.FullName, Root);
        try
        {
            var entry = Snapshot(Item);
            var receipt = new CloudFilesReceipt(7);
            receipt.Record(1, entry.Path, false, entry.Identity);
            await store.SaveAsync(receipt, default);
            await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveAsync(new(3), new(true)));
            var loaded = await store.ReadAsync(default);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(7L, loaded.RootId);
            CollectionAssert.AreEqual(entry.Identity, loaded.Require(1, entry.Path, false).Identity);
            var other = CloudFilesSnapshot.RootIdentity(@"D:\test", "other", "test-user");
            Assert.IsNull(await CloudFilesReceipt.Store(directory.FullName, other).ReadAsync(default));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally
        {
            store.Delete();
            directory.Delete();
        }
    }

    [TestMethod]
    public void RangesRespectPageBoundariesEofAndLongOffsets()
    {
        Assert.AreEqual(new CloudRange(4096, 8192), CloudRange.Required(4100, 10, 9000));
        Assert.AreEqual(new CloudRange(8192, 9000), CloudRange.Required(8222, -1, 9000));
        Assert.AreEqual(new CloudRange(0, 3), CloudRange.Required(0, 4096, 3));
        Assert.AreEqual(long.MaxValue, CloudRange.Required(long.MaxValue - 1, 5, long.MaxValue).End);
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudRange.Required(0, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CloudRange.Required(-1, 20, 30));
    }

    [TestMethod]
    public async Task VerifiesEntireFileBeforeDeliveringAlignedSlicesAndDeletesTemporaryFile()
    {
        var sink = new Sink();
        var data = new byte[CloudFilesTransfers.BlockSize * 2 + 107];
        new Random(5).NextBytes(data);
        var entry = Snapshot(Item with { Size = data.Length, Sha1 = Convert.ToHexStringLower(SHA1.HashData(data)) });
        string? path = null;
        var transfers = new CloudFilesTransfers(async (item, stream, token) =>
        {
            path = ((FileStream)stream).Name;
            await stream.WriteAsync(data, token);
            Assert.IsFalse(sink.Results.Reader.TryPeek(out _));
        }, sink);
        transfers.Publish(new() { [1] = entry });
        transfers.Fetch(Request, 1, data.Length, entry.Identity, new CloudRange(4096, data.Length));
        var first = await sink.NextAsync();
        var last = await sink.NextAsync();
        await transfers.StopAsync();
        Assert.AreEqual(CloudFilesTransfers.BlockSize, first.Bytes.Length);
        Assert.AreEqual(4096L, first.Range.Start);
        Assert.AreEqual(first.Range.End, last.Range.Start);
        Assert.AreEqual((long)data.Length, last.Range.End);
        CollectionAssert.AreEqual(data[4096..], first.Bytes.Concat(last.Bytes).ToArray());
        Assert.IsNotNull(path);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task InvalidContentFailsBeforeSendingAnyBytes()
    {
        foreach (var item in new[] { Item with { Size = 4 }, Item with { Size = 2 }, Item with { Sha1 = new string('0', 40) } })
        {
            var sink = new Sink();
            var transfers = new CloudFilesTransfers(WriteAsync, sink);
            var entry = Snapshot(item);
            transfers.Publish(new() { [1] = entry });
            transfers.Fetch(Request, 1, item.Size, entry.Identity, new CloudRange(0, item.Size));
            var result = await sink.NextAsync();
            await transfers.StopAsync();
            Assert.AreEqual(CloudFileStatus.ValidationFailed, result.Status);
            Assert.IsEmpty(result.Bytes);
        }
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task ProtectedOrDeniedFileNeverDeliversStagedBytes(bool encrypted, bool unconfirmed)
    {
        var sink = new Sink();
        var transfers = new CloudFilesTransfers(async (item, file, token) =>
        {
            await WriteAsync(item, file, token);
            if (!encrypted) throw new CloudItemAccessException();
            throw new CloudEncryptionException(isUnconfirmed: unconfirmed);
        }, sink);
        var entry = Snapshot(Item);
        transfers.Publish(new() { [1] = entry });
        transfers.Fetch(Request, 1, Item.Size, entry.Identity, new CloudRange(0, Item.Size));
        var result = await sink.NextAsync();
        await transfers.StopAsync();
        Assert.AreEqual(unconfirmed ? 0xC000CF12u : 0xC000CF18u, (uint)result.Status);
        Assert.AreEqual(unconfirmed ? CloudFileStatus.Unsuccessful : CloudFileStatus.AccessDenied, result.Status);
        Assert.IsEmpty(result.Bytes);
        Assert.IsFalse(sink.Results.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PartialRefreshCancelsOldReadsAndOnlyKeepsApprovedFilesEvenOnConflict(bool conflict)
    {
        var sink = new Sink();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hidden = Snapshot(Item with { Id = "hidden", Name = "hidden.txt" });
        var visible = Snapshot(Item);
        var transfers = new CloudFilesTransfers(async (item, file, token) =>
        {
            if (item.Id == hidden.Item.Id && started.TrySetResult())
                await Task.Delay(Timeout.Infinite, token);
            await WriteAsync(item, file, token);
        }, sink);
        var range = new CloudRange(0, Item.Size);
        transfers.Publish(new() { [1] = hidden, [2] = visible });
        transfers.Fetch(Request, 1, Item.Size, hidden.Identity, range);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var partial = new CloudSnapshot([new(Item.Name, Item)], ProtectedCount: 1);
        if (conflict)
            await Assert.ThrowsAsync<CloudFolderException>(() => transfers.RefreshAsync(Root, partial,
                _ => throw CloudFilesSnapshot.Conflict("external.txt"), default));
        else
            await transfers.RefreshAsync(Root, partial, snapshot => new() { [2] = snapshot.Children.Single() }, default);
        Assert.AreEqual(CloudFileStatus.Cancelled, (await sink.NextAsync()).Status);
        transfers.Fetch(Request, 1, Item.Size, hidden.Identity, range);
        Assert.AreEqual(CloudFileStatus.NotInSync, (await sink.NextAsync()).Status);
        transfers.Fetch(Request, 2, Item.Size, visible.Identity, range);
        Assert.AreEqual(CloudFileStatus.Success, (await sink.NextAsync()).Status);

        await transfers.RefreshAsync(Root, new([], ProtectedCount: 2), _ => [], default);
        transfers.Fetch(Request, 2, Item.Size, visible.Identity, range);
        Assert.AreEqual(CloudFileStatus.NotInSync, (await sink.NextAsync()).Status);
        await transfers.StopAsync();
    }

    [TestMethod]
    public async Task CancelledPartialPreparationRevokesOldAccessUntilSuccessfulRefresh()
    {
        var sink = new Sink();
        var transfers = new CloudFilesTransfers(WriteAsync, sink);
        var entry = Snapshot(Item);
        var range = new CloudRange(0, Item.Size);
        transfers.Publish(new() { [1] = entry });
        var partial = new CloudSnapshot([new("other.txt", Item with { Id = "other" })], ProtectedCount: 1);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            transfers.RefreshAsync(Root, partial, _ => throw new InvalidOperationException(), new(true)));
        transfers.Fetch(Request, 1, Item.Size, entry.Identity, range);
        Assert.AreEqual(CloudFileStatus.NotInSync, (await sink.NextAsync()).Status);

        await transfers.RefreshAsync(Root, new([new(Item.Name, Item)]),
            snapshot => new() { [1] = snapshot.Children.Single() }, default);
        transfers.Fetch(Request, 1, Item.Size, entry.Identity, range);
        Assert.AreEqual(CloudFileStatus.Success, (await sink.NextAsync()).Status);
        await transfers.StopAsync();
    }

    [TestMethod]
    public async Task FailedAndCancelledApplyRestoreValidFilesButRejectNewVersionsAndOtherAccounts()
    {
        var sink = new Sink();
        var transfers = new CloudFilesTransfers(WriteAsync, sink);
        var entry = Snapshot(Item);
        transfers.Publish(new() { [1] = entry });
        var snapshot = new CloudSnapshot([new(Item.Name, Item)]);
        await Assert.ThrowsAsync<IOException>(() =>
            transfers.RefreshAsync(Root, snapshot, _ => throw new IOException(), default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            transfers.RefreshAsync(Root, snapshot, _ => throw new OperationCanceledException(), default));
        var other = CloudFilesSnapshot.RootIdentity(@"D:\test", "test-b", "test-user");
        var foreign = new CloudFilesSnapshot(other, snapshot, default).Children.Single();
        foreach (var invalid in new[] { Snapshot(Item with { Revision = "2" }), foreign })
        {
            transfers.Fetch(Request, 1, 3, invalid.Identity, new CloudRange(0, 3));
            Assert.AreEqual(CloudFileStatus.NotInSync, (await sink.NextAsync()).Status);
        }
        transfers.Fetch(Request, 1, 3, entry.Identity, new CloudRange(0, 3));
        Assert.AreEqual(CloudFileStatus.Success, (await sink.NextAsync()).Status);
        await Assert.ThrowsAsync<IOException>(() =>
            transfers.RefreshAsync(Root, new([]), _ => throw new IOException(), default));
        transfers.Fetch(Request, 1, 3, entry.Identity, new CloudRange(0, 3));
        Assert.AreEqual(CloudFileStatus.NotInSync, (await sink.NextAsync()).Status);
        await transfers.StopAsync();
    }

    [TestMethod]
    public void ReconnectRequiresOriginalIdPathRevisionAndExactDownloadedContents()
    {
        var original = new byte[] { 10, 20, 30 };
        var item = Item with { Sha1 = Convert.ToHexString(SHA1.HashData(original)) };
        var entry = Snapshot(item);
        var receipt = new CloudFilesReceipt(55);
        using var file = new FileStream(Path.Join(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        file.Write(original);
        Assert.Throws<IOException>(() => receipt.Require(1, entry.Path, false));
        receipt.Record(1, entry.Path, false, entry.Identity);
        receipt.Verify(1, entry, 3, file.SafeFileHandle, default);
        Assert.Throws<IOException>(() => receipt.Require(2, entry.Path, false));
        Assert.Throws<IOException>(() => receipt.Require(1, "other.txt", false));
        Assert.Throws<IOException>(() => receipt.Require(1, entry.Path, true));
        Assert.Throws<IOException>(() => receipt.Verify(1, Snapshot(item with { Revision = "changed" }),
            3, file.SafeFileHandle, default));
        Assert.Throws<IOException>(() => receipt.Verify(1, entry, 2, file.SafeFileHandle, default));
        file.Position = 0;
        file.Write(new byte[] { 10, 20, 31 });
        Assert.Throws<IOException>(() => receipt.Verify(1, entry, 3, file.SafeFileHandle, default));
        var missingHash = Snapshot(Item);
        receipt.Record(2, missingHash.Path, false, missingHash.Identity);
        Assert.Throws<IOException>(() => receipt.Verify(2, missingHash, 3, file.SafeFileHandle, default));
    }

    [TestMethod]
    public async Task CancellationUsesRequestKeyAndDisconnectDrainsAllDownloads()
    {
        var sink = new Sink();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var transfers = new CloudFilesTransfers(async (_, _, token) =>
        {
            if (Interlocked.Increment(ref count) == 2) started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, sink);
        var entry = Snapshot(Item);
        var range = new CloudRange(0, 3);
        transfers.Publish(new() { [1] = entry });
        transfers.Fetch(Request, 1, 3, entry.Identity, range);
        var other = Request with { Request = 91 };
        transfers.Fetch(other, 1, 3, entry.Identity, range);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        transfers.Cancel(other, range, timedOut: true);
        var first = await sink.NextAsync();
        Assert.AreEqual(other, first.Request);
        Assert.AreEqual(CloudFileStatus.Timeout, first.Status);
        await transfers.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var second = await sink.NextAsync();
        Assert.AreEqual(Request, second.Request);
        Assert.AreEqual(CloudFileStatus.Cancelled, second.Status);
        transfers.Fetch(Request, 1, 3, entry.Identity, range);
        Assert.AreEqual(CloudFileStatus.Cancelled, (await sink.NextAsync()).Status);
        Assert.AreEqual(2, count);
    }

    [TestMethod]
    public async Task DisjointCancellationRangesStopOnlyWhenTogetherTheyCoverTheRequest()
    {
        var sink = new Sink();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfers = new CloudFilesTransfers(async (_, _, token) =>
        {
            started.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
        }, sink);
        var entry = Snapshot(Item with { Size = 12288 });
        transfers.Publish(new() { [1] = entry });
        transfers.Fetch(Request, 1, entry.Item.Size, entry.Identity, new CloudRange(0, 12288));
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        transfers.Cancel(Request, new CloudRange(4096, 8192), false);
        transfers.Cancel(Request, new CloudRange(0, 4096), false);
        Assert.IsFalse(token.IsCancellationRequested);
        transfers.Cancel(Request, new CloudRange(8192, 12288), false);
        Assert.AreEqual(CloudFileStatus.Cancelled, (await sink.NextAsync()).Status);
        await transfers.StopAsync();
    }

    [TestMethod]
    public async Task FailedSecondBlockReportsOnlyUnsentBytes()
    {
        var sink = new Sink { RejectSecondBlock = true };
        var item = Item with { Size = CloudFilesTransfers.BlockSize + 5 };
        var transfers = new CloudFilesTransfers((_, file, _) =>
        {
            file.SetLength(item.Size);
            return Task.CompletedTask;
        }, sink);
        var entry = Snapshot(item);
        transfers.Publish(new() { [1] = entry });
        transfers.Fetch(Request, 1, item.Size, entry.Identity, new CloudRange(0, item.Size));
        Assert.AreEqual(CloudFileStatus.Success, (await sink.NextAsync()).Status);
        var failure = await sink.NextAsync();
        Assert.AreEqual(CloudFileStatus.Unsuccessful, failure.Status);
        Assert.AreEqual(new CloudRange(CloudFilesTransfers.BlockSize, item.Size), failure.Range);
        Assert.IsEmpty(failure.Bytes);
        await transfers.StopAsync();
    }

    [TestMethod]
    public async Task RollbackOnlyRemovesRegistrationsCreatedByCurrentAttemptAndCanRetry()
    {
        var state = new CloudFilesRegistration();
        var releases = 0;
        Task Unregister()
        {
            releases++;
            return Task.CompletedTask;
        }

        await state.ReleaseAsync(true, Unregister);
        state.Attach(created: false);
        await state.ReleaseAsync(true, Unregister);
        Assert.IsTrue(state.Owned);
        Assert.AreEqual(0, releases);
        await state.ReleaseAsync(false, Unregister);
        Assert.AreEqual(1, releases);
        Assert.IsFalse(state.Owned);
        state.Attach(created: true);
        await Assert.ThrowsAsync<IOException>(() => state.ReleaseAsync(true, () => throw new IOException()));
        Assert.IsTrue(state.Owned);
        await state.ReleaseAsync(true, Unregister);
        await state.ReleaseAsync(true, Unregister);
        Assert.AreEqual(2, releases);
        state.Attach(created: true);
        state.Retain();
        await state.ReleaseAsync(true, Unregister);
        Assert.AreEqual(2, releases);
        Assert.IsTrue(state.Owned);
    }

    [TestMethod]
    public void FolderConflictsUseRelativeSafeMessages()
    {
        var error = Assert.Throws<CloudFolderException>(() => new CloudFilesReceipt(7).Require(1, @"docs\a.txt", false));
        Assert.Contains(@"docs\a.txt", error.Message);
        Assert.DoesNotContain("private", CloudFilesSnapshot.Conflict(@"D:\private\root").Message);
        Assert.DoesNotContain("\u202e", CloudFilesSnapshot.Conflict("a\u202eb").Message);
        Assert.DoesNotContain("\n", CloudFilesSnapshot.Conflict("a\nb").Message);
    }

    [TestMethod]
    public async Task DisconnectedAdapterAndRepeatedDisposalUseNoWindowsRegistration()
    {
        var adapter = new WindowsCloudFiles();
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ApplyAsync(new([]), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.OpenFolderAsync(default));
        await adapter.RollbackAsync(default);
        await adapter.DisconnectAsync(true, default);
        await adapter.DisposeAsync();
        await adapter.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => adapter.ApplyAsync(new([]), default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => adapter.OpenFolderAsync(default));
    }

    private static CloudFilesSnapshot.Entry Snapshot(CloudItem item, string? path = null) =>
        new CloudFilesSnapshot(Root, new([new(path ?? item.Name, item)]), default).Children.Single();

    private static Task WriteAsync(CloudItem item, Stream destination, CancellationToken token) =>
        destination.WriteAsync(new byte[] { 1, 2, 3 }, token).AsTask();

    private sealed record Result(CloudRequest Request, CloudRange Range, CloudFileStatus Status, byte[] Bytes);

    private sealed class Sink : ICloudTransferSink
    {
        public bool RejectSecondBlock { get; init; }
        public Channel<Result> Results { get; } = Channel.CreateUnbounded<Result>();
        public void Report(CloudRequest request, long total, long completed) { }
        public void Execute(CloudRequest request, CloudRange range, CloudFileStatus status, ReadOnlySpan<byte> data)
        {
            if (RejectSecondBlock && status == CloudFileStatus.Success && range.Start == CloudFilesTransfers.BlockSize)
                throw new IOException();
            Results.Writer.TryWrite(new Result(request, range, status, data.ToArray()));
        }

        public Task<Result> NextAsync() => Results.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
