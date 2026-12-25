using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static OhMyHyperConnect.Cloud.CloudFilesSnapshot;

namespace OhMyHyperConnect.Cloud;

// 显式注销会使完整占位符变成普通文件。只记下本账号、原目录和原文件的归属证据，不保存文件名和内容。
internal sealed record CloudFilesReceipt(long RootId)
{
    internal sealed record Evidence(string PathHash, bool Directory, byte[] Identity);
    public Dictionary<long, Evidence> Items { get; init; } = [];

    internal static ProtectedCloudFile<CloudFilesReceipt> Store(string directory, byte[] identity) =>
        new(directory, $"receipt-{Convert.ToHexStringLower(identity)}.dpapi", identity, 64 * 1024 * 1024);

    private static string PathHash(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));

    internal void Record(long id, string path, bool directory, ReadOnlySpan<byte> identity) =>
        Items.Add(id, new Evidence(PathHash(path), directory, identity.ToArray()));

    internal Evidence Require(long id, string path, bool directory)
    {
        if (!Items.TryGetValue(id, out var proof) || proof.Directory != directory || proof.PathHash != PathHash(path))
            throw Conflict(path);
        return proof;
    }

    internal void Verify(long id, Entry entry, long size, SafeFileHandle handle, CancellationToken token)
    {
        var proof = Require(id, entry.Path, entry.Item.IsFolder);
        if (!entry.Identity.AsSpan().SequenceEqual(proof.Identity)) throw Conflict(entry.Path);
        if (entry.Item.IsFolder) return;
        if (size != entry.Item.Size || (size > 0 && string.IsNullOrEmpty(entry.Item.Sha1))) throw Conflict(entry.Path);
        if (string.IsNullOrEmpty(entry.Item.Sha1)) return;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long offset = 0;
            while (offset < size)
            {
                token.ThrowIfCancellationRequested();
                var count = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(size - offset, buffer.Length)), offset);
                if (count == 0) throw Conflict(entry.Path);
                hash.AppendData(buffer, 0, count);
                offset += count;
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(entry.Item.Sha1, StringComparison.OrdinalIgnoreCase))
                throw Conflict(entry.Path);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
