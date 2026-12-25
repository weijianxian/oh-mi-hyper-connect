using OhMyHyperConnect.Transfer;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class ReceiveSettingsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("omhc-receive-");
    private readonly AccountTests.OfflineXiaomi _server = new();
    private string Settings => Path.Combine(_root.FullName, "Account");
    private XiaomiAccountService CreateService() => new(Settings, _server.CreateHandler);

    public void Dispose()
    {
        _server.Dispose();
        _root.Delete(recursive: true);
    }

    [TestMethod]
    public async Task FolderPersistsWithoutLoginAndFailedOrCancelledChangesKeepThePreviousSelection()
    {
        var service = CreateService();
        Assert.IsNull(await service.LoadReceiveFolderAsync(default));
        var first = _root.CreateSubdirectory("文档").FullName;
        var next = _root.CreateSubdirectory("新目录").FullName;
        Assert.AreEqual(first, await service.SaveReceiveFolderAsync(first + Path.DirectorySeparatorChar, default));
        Assert.AreEqual(first, await CreateService().LoadReceiveFolderAsync(default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveReceiveFolderAsync("relative", default));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            service.SaveReceiveFolderAsync(Path.Combine(next, "不存在"), default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.SaveReceiveFolderAsync(next, new CancellationToken(true)));
        var path = Path.Combine(Settings, "receive-folder.dpapi");
        using (File.OpenRead(path))
        {
            var error = await Assert.ThrowsAsync<Exception>(() => service.SaveReceiveFolderAsync(next, default));
            Assert.IsTrue(error is IOException or UnauthorizedAccessException);
        }
        Assert.AreEqual(first, await CreateService().LoadReceiveFolderAsync(default));
        Assert.IsEmpty(_root.GetFiles("*.tmp", SearchOption.AllDirectories));
        await service.SaveReceiveFolderAsync(next, default);
        Directory.Delete(next);
        Assert.AreEqual(next, await CreateService().LoadReceiveFolderAsync(default));
        Assert.IsFalse(Directory.Exists(next));
        Assert.AreEqual(0, _server.Requests);
    }

    [TestMethod]
    public async Task AutoReceiveIsOptInPerAccountAndFolderIsSharedAcrossLogins()
    {
        var service = CreateService();
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAutoReceiveAsync(true, default));
        var folder = _root.CreateSubdirectory("接收").FullName;
        await service.SaveReceiveFolderAsync(folder, default);
        await service.SignInAsync(_ => Task.CompletedTask, default);
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        await service.SaveAutoReceiveAsync(true, default);
        var restored = CreateService();
        Assert.IsTrue(await restored.RestoreAsync(default));
        Assert.IsTrue(await restored.LoadAutoReceiveAsync(default));
        restored.SignOut();
        Assert.IsFalse(await restored.LoadAutoReceiveAsync(default));
        _server.UserId = 987654;
        await restored.SignInAsync(_ => Task.CompletedTask, default);
        Assert.IsFalse(await restored.LoadAutoReceiveAsync(default));
        Assert.AreEqual(folder, await restored.LoadReceiveFolderAsync(default));
        await restored.SaveAutoReceiveAsync(false, default);
        restored.SignOut();
        _server.UserId = 123456;
        await restored.SignInAsync(_ => Task.CompletedTask, default);
        Assert.IsTrue(await restored.LoadAutoReceiveAsync(default));
    }

    [TestMethod]
    public async Task ConcurrentChangesAreSerializedAndCorruptOrMismatchedPreferencesFailClosed()
    {
        var service = CreateService();
        await service.SignInAsync(_ => Task.CompletedTask, default);
        var first = _root.CreateSubdirectory("A").FullName;
        var second = _root.CreateSubdirectory("B").FullName;
        await Task.WhenAll(
            service.SaveReceiveFolderAsync(first, default),
            service.SaveAutoReceiveAsync(true, default),
            service.SaveReceiveFolderAsync(second, default),
            service.SaveAutoReceiveAsync(false, default));
        Assert.AreEqual(second, await service.LoadReceiveFolderAsync(default));
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.SaveAutoReceiveAsync(true, new CancellationToken(true)));
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        var preference = Directory.GetFiles(Settings, "auto-receive-*.dpapi").Single();
        await File.WriteAllBytesAsync(preference, XiaomiSessionProtection.Protect(new { Uid = "987654", Enabled = true }));
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        await File.WriteAllBytesAsync(preference, [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(Settings, "receive-folder.dpapi"), [4, 5, 6]);
        Assert.IsFalse(await service.LoadAutoReceiveAsync(default));
        Assert.IsNull(await service.LoadReceiveFolderAsync(default));
        await service.SaveAutoReceiveAsync(true, default);
        Assert.IsTrue(await service.LoadAutoReceiveAsync(default));
        Assert.IsEmpty(_root.GetFiles("*.tmp", SearchOption.AllDirectories));
    }
}
