using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

/// <summary>云盘文件另存。下载、回读校验、重命名和失败清理均使用同一独占句柄。</summary>
public static partial class CloudFileSave
{
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;

    public static ICloudFileSave Create(string path, string syncRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (path.Length >= 32767) throw new PathTooLongException();
        path = path.Replace('/', '\\');
        if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1..3] != @":\")
            throw new CloudFolderException("请选择本机磁盘上的保存位置。");
        var parts = path[3..].Split('\\');
        if (!parts.All(CloudEntry.IsValidName))
            throw new CloudFolderException("请使用有效的 Windows 文件名和保存路径。");
        if (path.Equals(syncRoot, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(syncRoot + "\\", StringComparison.OrdinalIgnoreCase))
            throw new CloudFolderException("小米云盘为只读目录，请另选保存位置。");

        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new CloudFolderException("请选择本机磁盘上的保存位置。");
        var ntfs = drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        var parents = new Stack<SafeFileHandle>();
        try
        {
            // 先固定实际卷，再逐级打开目录。持有整条路径，排除重命名、替换和链接跳转。
            parents.Push(OpenDirectory(@"\\?\" + drive.Name));
            var directory = VolumePath(parents.Peek());
            for (var index = 0; index < parts.Length - 1; index++)
            {
                token.ThrowIfCancellationRequested();
                directory = Path.Join(directory, parts[index]);
                parents.Push(OpenDirectory(directory));
            }
            if (ntfs) CheckSyncRoot(parents.Peek());
            var target = Path.Join(directory, parts[^1]);
            if (Path.Exists(target)) throw NameConflict();
            token.ThrowIfCancellationRequested();
            var temporary = Path.Join(directory, $".omhc-{Guid.NewGuid():N}.tmp");
            if (target.Length >= 32767 || temporary.Length >= 32767) throw new PathTooLongException();
            const uint readWrite = 0xC0000000, delete = 0x10000, overlapped = 0x40000000;
            var handle = CreateFile(temporary, readWrite | delete, FileShare.None, 0, FileMode.CreateNew,
                OpenReparsePoint | overlapped, 0);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new CloudFolderException("无法创建临时文件，请检查保存位置的权限和可用空间。");
            }
            try
            {
                var stream = new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: true);
                return new Pending(stream, target, parents, ntfs);
            }
            catch
            {
                SetFileInformationByHandle(handle, FileDispositionInfo, 1, sizeof(int));
                handle.Dispose();
                throw;
            }
        }
        catch
        {
            foreach (var parent in parents) parent.Dispose();
            throw;
        }
    }

    private static unsafe SafeFileHandle OpenDirectory(string path, FileShare share = FileShare.Read)
    {
        const uint readAttributes = 0x80, traverse = 0x20, backupSemantics = 0x02000000, noRecall = 0x00100000;
        const int fileAttributeTagInfo = 9;
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint;
        var handle = CreateFile(path, readAttributes | traverse, share, 0, FileMode.Open,
            backupSemantics | OpenReparsePoint | noRecall, 0);
        if (!handle.IsInvalid &&
            GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var info, (uint)sizeof(TagInfo)) != 0 &&
            info.ReparseTag == 0 && (info.Attributes & mask) == FileAttributes.Directory)
            return handle;
        handle.Dispose();
        throw new CloudFolderException("无法访问保存位置，请选择不含链接的本地文件夹。");
    }

    private static unsafe string VolumePath(SafeFileHandle root)
    {
        // 只接受实际卷根，避免盘符指向另一目录，或下载时盘符重新映射。
        const uint volumeNameGuid = 1;
        const int capacity = 50;
        char* buffer = stackalloc char[capacity];
        var length = GetFinalPathNameByHandle(root, buffer, capacity, volumeNameGuid);
        if (length != capacity - 1 || buffer[capacity - 2] != '\\')
            throw new CloudFolderException("无法确认保存位置所在磁盘，请选择其他本地文件夹。");
        return new string(buffer, 0, (int)length);
    }

    private static unsafe void CheckSyncRoot(SafeFileHandle directory)
    {
        // 目录本身可能没有重解析标记，按句柄复核，覆盖盘符别名和短文件名。
        var result = CfGetSyncRootInfoByHandle(directory, StandardInfo, out _, (uint)sizeof(RootInfo), out _);
        if (result is NotUnderSyncRoot or NotCloudSyncRoot or NotCloudFile) return;
        throw new CloudFolderException("请选择云盘同步目录以外的本地文件夹。");
    }

    private static CloudFolderException NameConflict() => new("已有同名文件或文件夹，请更换文件名后另存。");

    private sealed class Pending(FileStream stream, string target, Stack<SafeFileHandle> parents, bool ntfs)
        : ICloudFileSave
    {
        private bool _committed;
        public Stream Content => stream;

        public unsafe void Commit(CancellationToken token)
        {
            if (_committed) throw new InvalidOperationException();
            // 重命名时系统还需以写入权限打开目标目录。先复核并持有新句柄，始终排除共享删除。
            var directory = OpenDirectory(Path.GetDirectoryName(target)!, FileShare.ReadWrite);
            parents.Pop().Dispose();
            parents.Push(directory);
            if (ntfs) CheckSyncRoot(directory);
            if (GetFileInformationByHandle(stream.SafeFileHandle, out var info) == 0 ||
                info.Links != 1 || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new CloudFolderException("无法确认临时文件的归属，请重新另存。");
            // Windows x64 FILE_RENAME_INFO。ReplaceIfExists 和 RootDirectory 均为零，
            // 偏移 16 是 UTF-16 字节数，偏移 20 是绝对路径，尾部保留终止符和对齐空间。
            const int fileRenameInfo = 3;
            var name = MemoryMarshal.AsBytes(target.AsSpan());
            var information = new byte[24 + name.Length];
            BinaryPrimitives.WriteInt32LittleEndian(information.AsSpan(16), name.Length);
            name.CopyTo(information.AsSpan(20));
            token.ThrowIfCancellationRequested();
            fixed (byte* data = information)
            {
                if (RenameByHandle(stream.SafeFileHandle, fileRenameInfo, data, (uint)information.Length) == 0)
                {
                    if (Marshal.GetLastPInvokeError() is 80 or 183 || Path.Exists(target)) throw NameConflict();
                    throw new CloudFolderException("无法保存文件，请检查文件名、目录权限和可用空间。");
                }
            }
            _committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (parents.Count == 0) return;
            try
            {
                if (!_committed && SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo,
                    1, sizeof(int)) == 0)
                    throw new CloudFolderException("无法清理本次下载的临时文件，请检查保存位置。");
            }
            finally
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                finally
                {
                    while (parents.TryPop(out var parent)) parent.Dispose();
                }
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* buffer, uint size, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int RenameByHandle(SafeFileHandle handle, int kind, byte* data, uint size);
}
