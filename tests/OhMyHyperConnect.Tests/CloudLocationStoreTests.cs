using OhMyHyperConnect.Cloud;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class CloudLocationStoreTests
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("OhMyHyperConnect-location-");

    [TestCleanup]
    public void Cleanup() => _directory.Delete(true);

    [TestMethod]
    public async Task RestoreOnlyTheSelectedAccountAndForgetOnDisconnect()
    {
        var store = new CloudLocationStore(_directory.FullName);
        Assert.IsNull(await store.LoadAsync("100", default));
        await store.SaveAsync("100", @"C:\云盘", default);
        var previous = Directory.GetFiles(_directory.FullName).Single();
        await store.SaveAsync("200", @"D:\资料", default);
        await store.SaveAsync("200", @"D:\文件", default);
        var restored = new CloudLocationStore(_directory.FullName);
        Assert.AreEqual(@"C:\云盘", await restored.LoadAsync("100", default));
        Assert.AreEqual(@"D:\文件", await restored.LoadAsync("200", default));

        // 把有效记录换到另一账号名下，也不能自动挂载别人的路径。
        var current = Directory.GetFiles(_directory.FullName).Single(file => file != previous);
        File.Copy(previous, current, overwrite: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => restored.LoadAsync("200", default));
        await restored.SaveAsync("100", null, default);
        Assert.IsNull(await restored.LoadAsync("100", default));
        Assert.IsTrue(File.Exists(current));
    }

    [TestMethod]
    public async Task CancellationLeavesTheSavedFolderIntact()
    {
        var store = new CloudLocationStore(_directory.FullName);
        await store.SaveAsync("100", @"C:\原目录", default);
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveAsync("100", @"E:\新目录", cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveAsync("100", null, cancelled));
        Assert.AreEqual(@"C:\原目录", await store.LoadAsync("100", default));
        Assert.AreEqual(1, Directory.GetFiles(_directory.FullName).Length);
    }
}
