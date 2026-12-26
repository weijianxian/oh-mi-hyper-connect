using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

public static partial class CloudMediaFiles
{
    private sealed record BackupTarget(string? Group, long RootId, long? GroupId);

    private static string? GroupName(string? label)
    {
        if (label == null) return null;
        var result = new StringBuilder();
        foreach (var value in label)
        {
            if (result.Length >= 160 && !char.IsLowSurrogate(value)) break;
            var invalid = char.IsControl(value) || "<>:\"/\\|?*".Contains(value) ||
                value is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
            result.Append(invalid ? '_' : value);
        }
        var name = result.ToString().Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) return "未命名相册";
        if (!CloudEntry.IsValidName(name)) name = "_" + name;
        if (!CloudEntry.IsValidName(name)) throw InvalidGroup();
        return name;
    }

    // 预览和保存共用逐级核对。预览时缺少分类目录视为空，只在实际保存时创建这一层。
    private sealed class BackupDirectory : IDisposable
    {
        private readonly Stack<SafeFileHandle> _guards = new();
        private bool _created;

        internal string Folder { get; }
        internal long RootId { get; }
        internal long? GroupId { get; }

        internal BackupDirectory(string folder, string? group, bool create, CancellationToken token,
            BackupTarget? planned = null)
        {
            if (!Path.IsPathFullyQualified(folder)) throw new CloudMediaDestinationException();
            var root = new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder));
            if (root.FullName.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                root.FullName.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new CloudMediaDestinationException();

            var parents = new Stack<string>();
            for (DirectoryInfo? part = root; part != null; part = part.Parent)
            {
                token.ThrowIfCancellationRequested();
                if (part.Parent != null && !CloudEntry.IsValidName(part.Name))
                    throw new CloudMediaDestinationException();
                parents.Push(part.FullName);
            }
            try
            {
                foreach (var path in parents)
                {
                    token.ThrowIfCancellationRequested();
                    _guards.Push(OpenBackupEntry(path, directory: true, out var info));
                    RootId = info.FileId;
                }
                if (planned != null && RootId != planned.RootId) throw new CloudMediaDestinationException();
                Folder = root.FullName;
                if (group == null) return;
                if (!CloudEntry.IsValidName(group)) throw InvalidGroup();
                Folder = Path.Join(Folder, group);
                token.ThrowIfCancellationRequested();
                if (!BackupEntryExists(Folder, out var entry))
                {
                    if (planned?.GroupId != null) throw InvalidGroup();
                    if (!create) return;
                    _created = CreateDirectory(NativePath(Folder), 0) != 0;
                    if (!_created && (Marshal.GetLastPInvokeError() is not (80 or 183) ||
                        !BackupEntryExists(Folder, out entry)))
                        throw InvalidGroup();
                }
                // 排除同名普通文件和恰好匹配其他目录的 8.3 短名。
                if (!_created && (!entry.Attributes.HasFlag(FileAttributes.Directory) ||
                    !entry.Name.Equals(group, StringComparison.OrdinalIgnoreCase))) throw InvalidGroup();
                _guards.Push(OpenBackupEntry(Folder, directory: true, out var child));
                GroupId = child.FileId;
                if (planned?.GroupId is { } expected && expected != GroupId) throw InvalidGroup();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Keep() => _created = false;

        public void Dispose()
        {
            if (_created && GroupId is { } id)
            {
                _created = false;
                _guards.Pop().Dispose();
                // 父目录仍被固定。只按身份移除刚创建、首项未提交且为空的目录。
                const uint delete = 0x10000, readAttributes = 0x80;
                const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000, openNoRecall = 0x00100000;
                using var handle = CreateFile(NativePath(Folder), delete | readAttributes, FileShare.ReadWrite,
                    0, FileMode.Open, backupSemantics | openReparsePoint | openNoRecall, 0);
                if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info) != 0 &&
                    info.IsDirectory && info.FileId == id && (info.Attributes & UnavailableAttributes) == 0)
                    SetFileInformationByHandle(handle, 4, 1, sizeof(int));
            }
            while (_guards.TryPop(out var guard)) guard.Dispose();
        }
    }

    private static bool BackupEntryExists(string path, out BackupEntry entry)
    {
        var find = FindFirstFile(NativePath(path), out entry);
        if (find == -1)
        {
            if (Marshal.GetLastPInvokeError() == 2) return false;
            throw new CloudFolderException("无法核对目标位置，请检查路径和读取权限。");
        }
        FindClose(find);
        if ((entry.Attributes & UnavailableAttributes) != 0)
            throw new CloudFolderException("目标位置含链接或云占位符，请选择普通文件夹。");
        return true;
    }

    private static CloudFolderException InvalidGroup() =>
        new("无法使用分类文件夹，请检查重名、目录权限或重新选择保存位置。");

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDirectory(string path, nint security);
}
