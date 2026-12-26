using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

public static partial class CloudMediaFiles
{
    private const int MaxBackupNames = 10000;

    private static CloudFolderException TooManyCopies() => new("同名文件过多，请选择其他保存位置。");

    public static Task<CloudMediaSaveResult> SaveBackupAsync(string folder, CloudServiceItem item,
        CloudLibrary library, CloudMediaBackupOptions options, Func<Stream, CancellationToken, Task> download,
        CancellationToken cancellationToken) =>
        SaveBackupCoreAsync(folder, item, library, options, download, null, cancellationToken);

    private static async Task<CloudMediaSaveResult> SaveBackupCoreAsync(string folder, CloudServiceItem item,
        CloudLibrary library, CloudMediaBackupOptions options, Func<Stream, CancellationToken, Task> download,
        BackupTarget? planned, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, library.Lifetime);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        var name = BackupFileName(item);
        using var directory = new BackupDirectory(folder, planned?.Group, create: true, token, planned);
        if (options.Incremental &&
            await FindMatchAsync(directory.Folder, name, item, library, token).ConfigureAwait(false) is { } match)
            return new CloudMediaSaveResult(match, Skipped: true);

        string? warning = null;
        var saved = await SaveFileAsync(directory.Folder, item, async (output, ct) =>
        {
            await download(output, ct).ConfigureAwait(false);
            if (!options.PreserveTime) return;
            await output.FlushAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var time = item.Recording == null ? item.TakenAt : item.Recording.RecordedAt;
            if (time == null)
            {
                warning = item.Recording == null ? "缺少拍摄时间" : "缺少录制时间";
                return;
            }
            // 仅修改已校验、仍由本次保存独占的临时文件。已存在的文件始终按只读方式打开。
            try { File.SetLastWriteTimeUtc(((FileStream)output).SafeFileHandle, time.Value.UtcDateTime); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
            {
                warning = "无法设置文件修改时间";
            }
        }, token, backup: true).ConfigureAwait(false);
        directory.Keep();
        return new CloudMediaSaveResult(saved, TimeWarning: warning);
    }

    private static string BackupFileName(CloudServiceItem item)
    {
        var name = item.Recording == null ? item.Name : RecordingFileName(item.Name);
        if (!CloudEntry.IsValidName(name)) throw new CloudFolderException("文件名不符合 Windows 的要求。");
        if (item.Size is null or < 0 || item.Sha1 is not { Length: 40 } hash ||
            !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("云端原件缺少长度或 SHA-1 校验信息。");
        return name;
    }

    private static async Task<string?> FindMatchAsync(string directory, string name, CloudServiceItem item,
        CloudLibrary? verifyWith, CancellationToken token)
    {
        var size = item.Size!.Value;
        foreach (var path in ExistingOriginals(directory, name, size, token))
        {
            token.ThrowIfCancellationRequested();
            using var handle = OpenBackupEntry(path, directory: false, out var before);
            if (before.Size != size) continue;
            await using var input = new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
            byte[] digest;
            try { digest = await SHA1.HashDataAsync(input, token).ConfigureAwait(false); }
            catch (IOException) { throw new CloudFolderException("无法完整读取同名文件，请重试。"); }
            if (input.Position != size) throw new CloudFolderException("同名文件长度已改变，请重试。");
            if (!Convert.ToHexString(digest).Equals(item.Sha1, StringComparison.OrdinalIgnoreCase)) continue;

            // 预览只读本机。实际跳过前持有同一只读句柄，直到当前授权和存储信息复核成功。
            if (verifyWith != null) await verifyWith.VerifyMediaAccessAsync(item, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var after = InspectBackupEntry(handle, directory: false);
            if (after.FileId != before.FileId || after.Size != before.Size)
                throw new CloudFolderException("核对期间已有文件发生变化，请重试。");
            return path;
        }
        return null;
    }

    // 让文件系统按原名、编号前缀查找。即使编号有空缺，也无需为每项在托管端遍历整个目录。
    private static IEnumerable<string> ExistingOriginals(string directory, string name, long size,
        CancellationToken token)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0) stem = name;
        // CopyName 会为十位序号和括号、空格预留最多 13 个字符，也可能多截去一个高代理项。
        var pattern = name.Length <= 255 - 13 ? stem + " (*)*" : "* (*)*";
        foreach (var search in new[] { name, pattern })
        {
            token.ThrowIfCancellationRequested();
            var find = FindFirstFile(NativePath(Path.Join(directory, search)), out var entry);
            if (find == -1)
            {
                if (Marshal.GetLastPInvokeError() == 2) continue; // ERROR_FILE_NOT_FOUND
                throw new CloudMediaDestinationException();
            }
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    var candidate = entry.Name;
                    var matches = search == name ? candidate.Equals(name, StringComparison.OrdinalIgnoreCase) :
                        IsNumberedCopy(name, candidate);
                    if (!matches) continue;
                    if ((entry.Attributes & UnavailableAttributes) != 0)
                        throw new CloudFolderException("同名文件是链接或云端占位符，请选择普通文件夹。");
                    if ((entry.Attributes & FileAttributes.Directory) == 0 && entry.Size == size)
                        yield return Path.Join(directory, candidate);
                } while (FindNextFile(find, out entry) != 0);
                if (Marshal.GetLastPInvokeError() != 18) // ERROR_NO_MORE_FILES
                    throw new CloudFolderException("未能完整核对同名文件，请重试。");
            }
            finally { FindClose(find); }
        }
    }

    private static bool IsNumberedCopy(string name, string candidate)
    {
        var stem = Path.GetFileNameWithoutExtension(candidate);
        return Matches(stem) || stem != candidate && Matches(candidate);

        bool Matches(string part)
        {
            var start = part.LastIndexOf(" (", StringComparison.Ordinal);
            return start >= 0 && part.EndsWith(')') &&
                int.TryParse(part.AsSpan(start + 2, part.Length - start - 3), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index) && index > 0 &&
                candidate.Equals(CloudEntry.CopyName(name, index), StringComparison.OrdinalIgnoreCase);
        }
    }

    // Windows SDK WIN32_FIND_DATAW。只读取枚举属性、长度和长文件名。
    [StructLayout(LayoutKind.Explicit, Size = 592)]
    private unsafe struct BackupEntry
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(28)] private uint _sizeHigh;
        [FieldOffset(32)] private uint _sizeLow;
        [FieldOffset(44)] private fixed ushort _name[260];
        public readonly long Size => ((long)_sizeHigh << 32) | _sizeLow;
        public string Name
        {
            get
            {
                fixed (ushort* name = _name)
                {
                    var text = new ReadOnlySpan<char>(name, 260);
                    var length = text.IndexOf('\0');
                    return length > 0 ? text[..length].ToString() : throw new CloudFolderException("无法读取文件名。");
                }
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", ExactSpelling = true,
        SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindFirstFile(string pattern, out BackupEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int FindNextFile(nint handle, out BackupEntry entry);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int FindClose(nint handle);

    // FILE_ATTRIBUTE_RECALL_ON_OPEN / RECALL_ON_DATA_ACCESS 在部分提供程序上仅在枚举时可见。
    private const FileAttributes UnavailableAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline |
        FileAttributes.Device | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    private static string NativePath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static SafeFileHandle OpenBackupEntry(string path, bool directory, out HandleInfo info)
    {
        const uint openReparsePoint = 0x00200000, openNoRecall = 0x00100000, backupSemantics = 0x02000000;
        const uint readAttributes = 0x80, genericRead = 0x80000000, overlapped = 0x40000000;
        var handle = CreateFile(NativePath(path), directory ? readAttributes : genericRead,
            directory ? FileShare.ReadWrite : FileShare.Read, 0, FileMode.Open,
            openReparsePoint | openNoRecall | (directory ? backupSemantics : overlapped), 0);
        try
        {
            info = InspectBackupEntry(handle, directory);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static unsafe HandleInfo InspectBackupEntry(SafeFileHandle handle, bool directory)
    {
        const int fileAttributeTagInfo = 9;
        if (handle.IsInvalid || GetFileInformationByHandle(handle, out var info) == 0 ||
            GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var tag, (uint)sizeof(TagInfo)) == 0 ||
            info.IsDirectory != directory || tag.ReparseTag != 0 ||
            ((info.Attributes | tag.Attributes) & UnavailableAttributes) != 0)
        {
            if (directory) throw new CloudMediaDestinationException();
            throw new CloudFolderException("无法核对同名文件，请检查文件权限、占用状态和本地可用性。");
        }
        return info;
    }
}
