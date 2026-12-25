using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

/// <summary>用户明确选择保存的媒体文件，以及播放器持有期间有效的临时流。</summary>
public static class CloudMediaFiles
{
    public static async Task<string> SaveAsync(string folder, CloudServiceItem item,
        Func<Stream, CancellationToken, Task> download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || !CloudEntry.IsValidName(item.Name))
            throw new CloudFolderException("保存路径或文件名不符合 Windows 的要求。");
        var temporary = Path.Join(folder, $".omhc-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await download(stream, token).ConfigureAwait(false);
                if (stream.Length != item.Size) throw new InvalidDataException("下载内容不完整。");
            }
            for (var copy = 0; ; copy++)
            {
                token.ThrowIfCancellationRequested();
                var name = copy == 0 ? item.Name : CloudEntry.CopyName(item.Name, copy);
                var target = Path.Join(folder, name);
                try
                {
                    File.Move(temporary, target, overwrite: false);
                    return target;
                }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                {
                    // 同名文件可能在下载期间出现。仅重试最后的重命名。
                }
            }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    public static async Task<Stream> OpenPreviewAsync(CloudServiceItem item,
        Func<Stream, CancellationToken, Task> download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var temporary = Path.Join(Path.GetTempPath(), $"omhc-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await download(stream, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (stream.Length != item.Size) throw new InvalidDataException("下载内容不完整。");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
