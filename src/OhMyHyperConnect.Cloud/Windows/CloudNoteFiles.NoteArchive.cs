using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

public static partial class CloudNoteFiles
{
    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDirectory(string path, nint security);

    public static async Task<CloudNoteSaveResult> SaveArchiveAsync(string folder, CloudServiceItem item,
        CloudLibrary library, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, library.Lifetime);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            folder.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new CloudFolderException("请选择普通文件夹保存笔记。");

        var parent = new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder));
        var markdownName = FileName(item.Name);
        var stem = Path.GetFileNameWithoutExtension(markdownName);
        if (!CloudEntry.IsValidName(markdownName) || !CloudEntry.IsValidName(stem))
            throw new CloudFolderException("笔记名称不符合 Windows 的要求。");
        var temporary = Path.Join(parent.FullName, $".omhc-{Guid.NewGuid():N}.tmp");
        var parents = new Stack<string>();
        for (DirectoryInfo? part = parent; part != null; part = part.Parent) parents.Push(part.FullName);
        var guards = new List<SafeFileHandle>();
        var written = new Dictionary<string, (FileStream Stream, long Id)>(StringComparer.Ordinal);
        long? temporaryId = null;
        try
        {
            // 按层排除链接，写入期间保持父目录句柄，禁止重命名路径上的任一层。
            foreach (var directory in parents)
            {
                token.ThrowIfCancellationRequested();
                guards.Add(OpenArchiveEntry(directory, directory: true, out _));
            }
            // CreateDirectoryW 只接受本次新建的目录，绝不接管已有同名目录。
            if (CreateDirectory(temporary, 0) == 0)
                throw new CloudFolderException("无法创建笔记临时目录，请检查文件夹权限。");
            CloudNoteArchive archive;
            using (OpenArchiveEntry(temporary, directory: true, out var staging, remove: true))
            {
                temporaryId = staging.FileId;
                try
                {
                    archive = await library.ReadNoteArchiveAsync(item, SaveImageAsync, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (archive.Images.Files != written.Count) throw new InvalidDataException();
                    await WriteAsync(markdownName, Utf8.GetByteCount(archive.Markdown),
                        stream => WriteMarkdownAsync(stream, archive.Markdown, token), token).ConfigureAwait(false);
                    CheckArchiveContents();
                }
                finally
                {
                    // 下载后续图片时仍独占先前的文件，直至整篇复核完毕。
                    foreach (var file in written.Values) file.Stream.Dispose();
                }
            }

            // 同一父目录内仅重命名一次。重名时只换目标目录名，图片链接始终相对于篇内的 Markdown。
            for (var copy = 0; copy < 10000; copy++)
            {
                token.ThrowIfCancellationRequested();
                var name = copy == 0 ? stem : $"{stem} ({copy})";
                var target = Path.Join(parent.FullName, name);
                try
                {
                    Directory.Move(temporary, target);
                    temporaryId = null;
                    return new CloudNoteSaveResult(target, archive.Images);
                }
                catch (IOException) when (Directory.Exists(target) || File.Exists(target)) { }
            }
            throw new CloudFolderException("同名笔记目录过多，请选择其他保存位置。");
        }
        finally
        {
            if (temporaryId is { } id) RemoveTemporaryArchive(temporary, id, written);
            foreach (var guard in guards) guard.Dispose();
        }

        Task SaveImageAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            if (Path.GetExtension(name) is not (".jpg" or ".png" or ".gif") ||
                !name.StartsWith("image-", StringComparison.Ordinal) || bytes.IsEmpty)
                throw new InvalidDataException();
            return WriteAsync(name, bytes.Length, stream => stream.WriteAsync(bytes, ct).AsTask(), ct);
        }

        async Task WriteAsync(string name, int length, Func<Stream, Task> write, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!CloudEntry.IsValidName(name)) throw new InvalidDataException();
            var path = Path.Join(temporary, name);
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (GetFileInformationByHandle(stream.SafeFileHandle, out var info) == 0)
            {
                stream.Dispose();
                throw new CloudFolderException("无法确认笔记临时文件的归属。");
            }
            written.Add(path, (stream, info.FileId));
            await write(stream).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            if (stream.Length != length) throw new CloudFolderException("笔记文件未完整写入。");
        }

        void CheckArchiveContents()
        {
            var count = 0;
            foreach (var path in Directory.EnumerateFileSystemEntries(temporary))
            {
                token.ThrowIfCancellationRequested();
                if (!written.TryGetValue(path, out var file) ||
                    GetFileInformationByHandle(file.Stream.SafeFileHandle, out var info) == 0 ||
                    info.FileId != file.Id || info.Links != 1 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new CloudFolderException("笔记临时目录已被修改，请重新导出。");
                count++;
            }
            if (count != written.Count) throw new CloudFolderException("笔记临时目录中的文件不完整。");
        }
    }

    private static SafeFileHandle OpenArchiveEntry(string path, bool directory, out HandleInfo info,
        bool remove = false)
    {
        const uint readAttributes = 0x80, deleteAccess = 0x10000;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFile(path, readAttributes | (remove ? deleteAccess : 0), FileShare.ReadWrite, 0,
            FileMode.Open, backupSemantics | openReparsePoint, 0);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out info) != 0 &&
            info.IsDirectory == directory && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return handle;
        handle.Dispose();
        throw new CloudFolderException("无法确认笔记保存路径，请选择可写且不含链接的普通文件夹。");
    }

    private static void RemoveTemporaryArchive(string path, long id,
        Dictionary<string, (FileStream Stream, long Id)> written)
    {
        const int disposition = 4;
        try
        {
            using var directory = OpenArchiveEntry(path, directory: true, out var staging, remove: true);
            if (staging.FileId != id) return;
            foreach (var (file, expected) in written)
            {
                try
                {
                    using var handle = OpenArchiveEntry(file, directory: false, out var info, remove: true);
                    if (info.FileId == expected.Id) SetFileInformationByHandle(handle, disposition, 1, sizeof(int));
                }
                catch (CloudFolderException) { }
            }
            // 仅移除已空的自有目录，不递归处理其他进程新增的条目。
            SetFileInformationByHandle(directory, disposition, 1, sizeof(int));
        }
        catch (CloudFolderException) { }
    }
}
