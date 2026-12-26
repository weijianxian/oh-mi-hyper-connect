using System.Text;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

/// <summary>用户明确选择保存的媒体文件，以及播放器持有期间有效的临时流。</summary>
public static class CloudMediaFiles
{
    public static async Task<string> SaveAsync(string folder, CloudServiceItem item,
        Func<Stream, CancellationToken, Task> download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fileName = item.Recording == null ? item.Name : RecordingFileName(item.Name);
        if (!Path.IsPathFullyQualified(folder) || !CloudEntry.IsValidName(fileName))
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
                var name = copy == 0 ? fileName : CloudEntry.CopyName(fileName, copy);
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

    // 仅改录音的本地文件名。下载回调仍持有列表原对象，路径分隔符和无效扩展名交由入口拒绝。
    private static string RecordingFileName(string name)
    {
        if (CloudEntry.IsValidName(name) || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', '\0']) >= 0)
            return name;
        var trimmed = name.TrimEnd(' ', '.');
        if (trimmed.Length == 0) return name;
        var extension = Path.GetExtension(trimmed);
        if (extension.Length > 11 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit)) return name;

        // 为保留设备名所需的前缀和原扩展名预留空间，截断时保留完整的 UTF-16 字符。
        var length = Math.Min(trimmed.Length - extension.Length, 254 - extension.Length);
        if (length > 0 && char.IsHighSurrogate(trimmed[length - 1])) length--;
        var stem = new StringBuilder(length);
        foreach (var value in trimmed.AsSpan(0, length))
        {
            var invalid = char.IsControl(value) || "<>:\"|?*".Contains(value) ||
                value is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
            stem.Append(invalid ? '_' : value);
        }
        var title = stem.ToString().Trim(' ', '.');
        if (title.Length == 0) title = "录音";
        var candidate = title + extension;
        return CloudEntry.IsValidName(candidate) ? candidate : "_" + candidate;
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
