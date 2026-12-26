// 独立实现。一级文件夹分类参考 micloud-cli 的 note/converter.ts 中的 getNoteFilePath。
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

public static partial class CloudNoteFiles
{
    /// <summary>每次选择目录创建一个批次。实际打开目录和写入均在逐篇保存时执行。</summary>
    public static ICloudNoteFolderExport CreateFolderExport(string folder, CloudLibrary library, bool includeImages) =>
        new FolderExport(folder, library, includeImages);

    private sealed class FolderExport(string folder, CloudLibrary library, bool includeImages) : ICloudNoteFolderExport
    {
        private readonly Lock _gate = new();
        private readonly List<(string Path, SafeFileHandle Guard)> _parents = [];
        private readonly Dictionary<string, (string? Name, string Path, SafeFileHandle Guard)> _folders =
            new(StringComparer.Ordinal);
        private string? _root;
        private bool _saving;
        private bool _disposed;

        public async Task<CloudNoteSaveResult> SaveAsync(CloudServiceItem item, CancellationToken cancellationToken)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, library.Lifetime);
            var token = request.Token;
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_saving) throw new InvalidOperationException("请等待当前笔记导出完成。");
                _saving = true;
            }
            try
            {
                return await SaveOneAsync(item, token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _saving = false;
                    if (_disposed) ReleaseDirectories();
                }
            }
        }

        private async Task<CloudNoteSaveResult> SaveOneAsync(CloudServiceItem item, CancellationToken token)
        {
            library.CheckNoteExportAccess(item);
            string? markdown = null;
            if (!includeImages)
            {
                markdown = await library.ReadNoteMarkdownAsync(item, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                library.CheckNoteExportAccess(item);
            }

            var root = GuardRoot(token);
            if (item.Note is not { FolderId: { Length: > 0 } id } note)
                return await SaveToAsync(root).ConfigureAwait(false);

            // 同一 ID 仅复用本批次独占创建并一直持有的目录。不同 ID 即使清理后同名也另建目录。
            if (_folders.TryGetValue(id, out var existing))
            {
                if (existing.Name != note.FolderName) throw new InvalidDataException();
                CheckDirectory(existing.Path, existing.Guard);
                return await SaveToAsync(existing.Path).ConfigureAwait(false);
            }

            var created = CreateGroup(root, note.FolderName, token);
            try
            {
                var result = await SaveToAsync(created.Path).ConfigureAwait(false);
                _folders.Add(id, (note.FolderName, created.Path, created.Guard));
                return result;
            }
            catch
            {
                // 首篇未提交时仅按文件身份移除自己的空目录。验证后重试会重新核对授权和名称。
                created.Guard.Dispose();
                RemoveTemporaryArchive(created.Path, created.Id, []);
                throw;
            }

            async Task<CloudNoteSaveResult> SaveToAsync(string destination)
            {
                token.ThrowIfCancellationRequested();
                if (includeImages)
                    return await SaveArchiveAsync(destination, item, library, token).ConfigureAwait(false);
                var path = await CloudNoteFiles.SaveAsync(destination, item, markdown!, token).ConfigureAwait(false);
                return new CloudNoteSaveResult(path);
            }
        }

        private string GuardRoot(CancellationToken token)
        {
            if (_root != null)
            {
                foreach (var (path, guard) in _parents)
                {
                    token.ThrowIfCancellationRequested();
                    CheckDirectory(path, guard);
                }
                return _root;
            }

            if (!Path.IsPathFullyQualified(folder)) throw InvalidFolder();
            var root = new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder));
            if (root.FullName.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                root.FullName.StartsWith(@"\\.\", StringComparison.Ordinal)) throw InvalidFolder();

            var parents = new Stack<string>();
            for (DirectoryInfo? part = root; part != null; part = part.Parent) parents.Push(part.FullName);
            try
            {
                foreach (var path in parents)
                {
                    token.ThrowIfCancellationRequested();
                    _parents.Add((path, OpenArchiveEntry(path, directory: true, out _)));
                }
                return _root = root.FullName;
            }
            catch
            {
                ReleaseDirectories();
                throw;
            }
        }

        private static (string Path, SafeFileHandle Guard, long Id) CreateGroup(string root, string? name,
            CancellationToken token)
        {
            // 云端名称只作单个 Windows 路径段，沿用笔记标题的字符、设备名和长度处理。
            var label = name?.Trim(' ', '.');
            if (string.IsNullOrWhiteSpace(label)) label = "未命名文件夹";
            var stem = Path.GetFileNameWithoutExtension(FileName(label));
            if (!CloudEntry.IsValidName(stem)) throw InvalidFolder();
            for (var copy = 0; copy < 10000; copy++)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Join(root, copy == 0 ? stem : $"{stem} ({copy})");
                if (CreateDirectory(path, 0) != 0)
                {
                    var guard = OpenArchiveEntry(path, directory: true, out var info);
                    return (path, guard, info.FileId);
                }
                // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS。只对名称冲突换名，绝不打开冲突项。
                if (Marshal.GetLastPInvokeError() is not (80 or 183))
                    throw new CloudFolderException("无法创建笔记分类文件夹，请检查保存位置和写入权限。");
            }
            throw new CloudFolderException("同名文件夹过多，请选择其他保存位置。");
        }

        private static void CheckDirectory(string path, SafeFileHandle guard)
        {
            // 重新按路径逐级排除重解析点，并确认它仍指向批次持有的原目录。
            using var current = OpenArchiveEntry(path, directory: true, out var info);
            if (GetFileInformationByHandle(guard, out var original) == 0 || info.FileId != original.FileId)
                throw InvalidFolder();
        }

        private static CloudFolderException InvalidFolder() =>
            new("无法确认笔记保存路径，请选择可写且不含链接的普通文件夹。");

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                if (!_saving) ReleaseDirectories();
            }
        }

        private void ReleaseDirectories()
        {
            foreach (var entry in _folders.Values) entry.Guard.Dispose();
            _folders.Clear();
            foreach (var entry in _parents) entry.Guard.Dispose();
            _parents.Clear();
        }
    }
}
