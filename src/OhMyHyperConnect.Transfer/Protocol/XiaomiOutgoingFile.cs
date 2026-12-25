// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Security.Cryptography;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed record XiaomiOutgoingFile(
    string Path, string Name, long Size, string Id, string MimeType, byte[] Sha256, DateTime LastWriteUtc)
{
    internal static async Task<IReadOnlyList<XiaomiOutgoingFile>> PrepareAsync(
        IReadOnlyList<string> paths, Action<TransferProgress> report, CancellationToken cancellationToken)
    {
        if (paths.Count is 0 or > MiExpressTransfer.MaxFileCount)
            throw new ArgumentException($"一次可发送 1 到 {MiExpressTransfer.MaxFileCount} 个文件。", nameof(paths));

        var files = new List<XiaomiOutgoingFile>(paths.Count);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            report(new TransferProgress(TransferPhase.Preparing, 0, 0, info.Name));
            await using var source = OpenRead(info.FullName);
            var modified = File.GetLastWriteTimeUtc(source.SafeFileHandle);
            var digest = await SHA256.HashDataAsync(source, cancellationToken);
            files.Add(new XiaomiOutgoingFile(
                info.FullName, info.Name, source.Length, Guid.NewGuid().ToString(),
                MimeFor(info.Name), digest, modified));
        }
        return files;
    }

    internal FileStream OpenSource()
    {
        var source = OpenRead(Path);
        try
        {
            if (source.Length != Size || File.GetLastWriteTimeUtc(source.SafeFileHandle) != LastWriteUtc)
                throw new IOException("待发送文件已更改，请重新选择。");
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string MimeFor(string name) =>
        System.IO.Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".txt" or ".log" or ".md" => "text/plain",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".apk" => "application/vnd.android.package-archive",
            _ => "application/octet-stream",
        };
}
