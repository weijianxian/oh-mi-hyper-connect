using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class CloudMediaFilesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("omhc-export-");
    private static readonly byte[] Content = [1, 2, 3, 4];
    private static readonly CloudServiceItem Item = new("m", "录音.mp3", Size: Content.Length);

    private static Task WriteAsync(Stream stream, CancellationToken token) => stream.WriteAsync(Content, token).AsTask();

    public void Dispose() => _folder.Delete(true);

    [TestMethod]
    public async Task ConcurrentExportsPreserveExistingFilesAndDirectoryNames()
    {
        var original = Path.Join(_folder.FullName, Item.Name);
        await File.WriteAllTextAsync(original, "原文件");
        _folder.CreateSubdirectory("录音 (1).mp3");
        var paths = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            CloudMediaFiles.SaveAsync(_folder.FullName, Item, WriteAsync, default)));
        Assert.AreEqual("原文件", await File.ReadAllTextAsync(original));
        CollectionAssert.AreEquivalent(new[] { "录音 (2).mp3", "录音 (3).mp3", "录音 (4).mp3" },
            paths.Select(Path.GetFileName).ToArray());
        foreach (var path in paths) CollectionAssert.AreEqual(Content, await File.ReadAllBytesAsync(path));
        Assert.IsEmpty(_folder.GetFiles("*.tmp"));
    }

    [TestMethod]
    public async Task LongDuplicateNameKeepsTheExtensionAndWholeUnicodeCharacters()
    {
        var stem = new string('长', 246);
        var original = Item with { Name = stem + "📷123.mp3" };
        var first = await CloudMediaFiles.SaveAsync(_folder.FullName, original, WriteAsync, default);
        var copy = await CloudMediaFiles.SaveAsync(_folder.FullName, original, WriteAsync, default);
        Assert.AreEqual(original.Name, Path.GetFileName(first));
        Assert.AreEqual(stem + " (1).mp3", Path.GetFileName(copy));
        CollectionAssert.AreEqual(Content, await File.ReadAllBytesAsync(copy));
    }

    [TestMethod]
    [DataRow(@"..\escape.mp3")]
    [DataRow("file:stream")]
    [DataRow("nul.jpg")]
    public async Task UnsafeNamesAreRejectedBeforeDownloading(string name)
    {
        await Assert.ThrowsAsync<CloudFolderException>(() => CloudMediaFiles.SaveAsync(
            _folder.FullName, Item with { Name = name }, (_, _) => throw new AssertFailedException(), default));
        Assert.IsEmpty(_folder.GetFiles());
    }

    [TestMethod]
    public async Task IncompleteFailedAndCancelledWritesAreRemoved()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudMediaFiles.SaveAsync(
            _folder.FullName, Item, (_, _) => Task.CompletedTask, default));
        await Assert.ThrowsAsync<IOException>(() => CloudMediaFiles.SaveAsync(
            _folder.FullName, Item, (_, _) => throw new IOException(), default));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => CloudMediaFiles.SaveAsync(
            _folder.FullName, Item, async (stream, token) =>
            {
                await WriteAsync(stream, token);
                await stop.CancelAsync();
            }, stop.Token));
        Assert.IsEmpty(_folder.GetFiles());
    }

    [TestMethod]
    public async Task PreviewIsRewoundAndDeletedOnCloseOrFailure()
    {
        var stream = await CloudMediaFiles.OpenPreviewAsync(Item, WriteAsync, default);
        string path;
        await using (stream)
        {
            path = ((FileStream)stream).Name;
            var data = new byte[Content.Length];
            await stream.ReadExactlyAsync(data);
            CollectionAssert.AreEqual(Content, data);
        }
        Assert.IsFalse(File.Exists(path));
        await Assert.ThrowsAsync<IOException>(() => CloudMediaFiles.OpenPreviewAsync(Item, (destination, _) =>
        {
            path = ((FileStream)destination).Name;
            throw new IOException();
        }, default));
        Assert.IsFalse(File.Exists(path));
    }
}
