using System.Security.Cryptography;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class IncomingFileTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("omhc-incoming-");

    public void Dispose() => _directory.Delete(recursive: true);

    [TestMethod]
    [DataRow("")]
    [DataRow("..")]
    [DataRow("../上一级.txt")]
    [DataRow(@"folder\other")]
    [DataRow(@"C:\escape.exe")]
    [DataRow(@"\\server\share\file")]
    [DataRow("name:stream")]
    [DataRow("name.")]
    [DataRow("file ")]
    [DataRow("NUL.txt")]
    [DataRow("con .log")]
    [DataRow("lpt1")]
    [DataRow("COM².tar.gz")]
    [DataRow("文件\u202Excod.exe")]
    public void InvalidNamesAreRejectedBeforeConfirmation(string name)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => CreateFile(name, []));
        Assert.IsEmpty(_directory.GetFileSystemInfos());
    }

    [TestMethod]
    public void MalformedAndAmbiguousOffersAreRejected()
    {
        var request = new FileSendRequestBody();
        void Reject() => Assert.ThrowsExactly<InvalidDataException>(() => MiExpressTransfer.ParseManifest(request));
        Reject();
        var file = new WireFileInfo { Name = "照片.jpg", Id = "1", Size = 1 };
        request.Files.Add(file);
        file.Hash = "invalid";
        Reject();
        file.Hash = "";
        file.Size = ulong.MaxValue;
        Reject();
        file.Size = long.MaxValue;
        var second = new WireFileInfo { Name = "文本.txt", Id = "2", Size = 1 };
        request.Files.Add(second);
        Reject();
        file.Size = 1;
        second.Id = file.Id;
        Reject();
        second.Id = "";
        Reject();
        second.Id = "2";
        Assert.AreEqual(2, MiExpressTransfer.ParseManifest(request).Count);
    }

    [TestMethod]
    public async Task EarlyEofAndNonContiguousLanesReassembleExactly()
    {
        var file = CreateFile("日记.txt", [1, 2, 3, 4, 5, 6, 7]);
        var path = await SaveAsync(file,
            new(1, 7, []), new(1, 3, [4]), new(1, 6, [7]), new(1, 0, [1, 2]),
            new(1, 4, [5, 6]), new(1, 2, [3]));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, await File.ReadAllBytesAsync(path));
        Assert.AreEqual("日记.txt", Path.GetFileName(path));
        Assert.AreEqual(1, _directory.GetFiles().Length);
    }

    [TestMethod]
    public async Task InterruptedOrInvalidDataOnlyRemovesItsOwnTemporaryFile()
    {
        var file = CreateFile("keep.txt", [1, 2, 3, 4]);
        var existing = await SaveAsync(file, new(1, 0, [1, 2, 3, 4]), new(1, 4, []));
        var sentinel = Path.Combine(_directory.FullName, ".other.partial");
        await File.WriteAllTextAsync(sentinel, "keep");

        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => SaveAsync(file,
            new(1, 0, [1]), new(1, 4, [])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new(1, 2, [3]), new(1, 0, [1, 2, 3])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new(1, 0, [1, 2]), new(1, 1, [2, 3])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new(1, 0, [9, 9, 9, 9]), new(1, 4, [])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new XiaomiFileChunk(1, long.MaxValue, [4])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new XiaomiFileChunk(2, 0, [1, 2, 3, 4])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SaveAsync(file,
            new XiaomiFileChunk(1, 3, [])));

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(existing));
        Assert.AreEqual("keep", await File.ReadAllTextAsync(sentinel));
        Assert.AreEqual(2, _directory.GetFiles().Length);
    }

    [TestMethod]
    public async Task CancellationBeforePublicationLeavesNoFile()
    {
        using var stop = new CancellationTokenSource();
        var file = CreateFile("临时.bin", [1, 2]);
        var chunks = new Queue<XiaomiFileChunk>([new(1, 0, [1, 2]), new(1, 2, [])]);
        await Assert.ThrowsAsync<OperationCanceledException>(() => file.SaveAsync(
            _directory.FullName, 1, _ => ValueTask.FromResult(chunks.Dequeue()),
            _ => { }, stop.Cancel, stop.Token));
        Assert.IsEmpty(_directory.GetFileSystemInfos());
    }

    [TestMethod]
    public async Task ConcurrentCopiesNeverOverwriteAnExistingName()
    {
        const string name = "同名.txt";
        var existing = Path.Combine(_directory.FullName, name);
        await File.WriteAllTextAsync(existing, "keep");
        var copies = Enumerable.Range(1, 8).Select(async index =>
        {
            byte[] data = [(byte)index];
            var file = CreateFile(name, data);
            var path = await SaveAsync(file, new(1, 0, data), new(1, 1, []));
            CollectionAssert.AreEqual(data, await File.ReadAllBytesAsync(path));
            return path;
        });
        var paths = await Task.WhenAll(copies);
        Assert.AreEqual(8, paths.Distinct().Count());
        Assert.IsTrue(paths.Contains(Path.Combine(_directory.FullName, "同名 (1).txt")));
        Assert.AreEqual("keep", await File.ReadAllTextAsync(existing));
    }

    [TestMethod]
    public async Task ChangedOrMissingSourceIsNeverSilentlySkipped()
    {
        var path = Path.Combine(_directory.FullName, "change.txt");
        await File.WriteAllTextAsync(path, "before");
        var files = await XiaomiOutgoingFile.PrepareAsync([path], _ => { }, CancellationToken.None);
        await File.WriteAllTextAsync(path, "after");
        Assert.ThrowsExactly<IOException>(() => files[0].OpenSource());
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
            XiaomiOutgoingFile.PrepareAsync([path, path + ".missing"], _ => { }, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            XiaomiOutgoingFile.PrepareAsync(Enumerable.Repeat(path, 1001).ToArray(), _ => { }, CancellationToken.None));
    }

    private static IncomingFile CreateFile(string name, byte[] data) =>
        new(new WireFileInfo
        {
            Name = name,
            Size = (ulong)data.Length,
            Hash = Convert.ToHexString(SHA256.HashData(data)),
            Id = "file-id",
        });

    private Task<string> SaveAsync(IncomingFile file, params XiaomiFileChunk[] chunks)
    {
        var queue = new Queue<XiaomiFileChunk>(chunks);
        return file.SaveAsync(_directory.FullName, 1,
            _ => queue.TryDequeue(out var chunk)
                ? ValueTask.FromResult(chunk)
                : throw new EndOfStreamException(),
            _ => { }, () => { }, CancellationToken.None);
    }
}
