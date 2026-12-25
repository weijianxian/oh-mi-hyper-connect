using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;
using static OhMyHyperConnect.Cloud.CloudFilesSnapshot;

namespace OhMyHyperConnect.Cloud;

internal sealed class CloudFilesRoot
{
    private const ushort FullHydration = 2;
    private const ushort AlwaysFullPopulation = 3;
    private readonly string _path;
    private readonly byte[] _identity;
    private readonly ExplorerCloudFolder _explorer;
    private readonly ProtectedCloudFile<CloudFilesReceipt> _store;
    private long _fileId;
    private CloudFilesReceipt _receipt = new(0);
    internal CloudFilesRegistration Registration { get; } = new();

    internal bool Matches(byte[] identity) => identity.AsSpan().SequenceEqual(_identity);

    internal CloudFilesRoot(string path, byte[] identity, string stateDirectory, string userSid)
    {
        _path = path;
        _identity = identity;
        _explorer = new ExplorerCloudFolder(path, identity, userSid);
        _store = CloudFilesReceipt.Store(stateDirectory, identity);
    }

    internal async Task ConnectAsync(CloudFilesCallbacks callbacks, CancellationToken token)
    {
        using var guard = new RootGuard();
        var handle = guard.Open(_path, create: true, token);
        _fileId = InspectHandle(handle, _path, allowCloud: true).FileId;
        var registered = Registered(handle);
        if (registered) Registration.Attach(created: false);
        var saved = await _store.ReadAsync(token).ConfigureAwait(false);
        _receipt = saved?.RootId == _fileId ? saved : new(_fileId);
        InspectTree(null, token, registered: registered);

        try
        {
            await _explorer.EnsureAsync(registered, token).ConfigureAwait(false);
            RequireRegistration(handle);
            if (!registered) Registration.Attach(created: true);
            token.ThrowIfCancellationRequested();
            callbacks.Connect(_path, _fileId);
        }
        catch
        {
            // 系统注册可能已经写入，但随后的入口核验或连接失败。只撤销本次建立并核验归属的根。
            if (!registered && Registered(handle)) Registration.Attach(created: true);
            await Registration.ReleaseAsync(rollback: true, () =>
            {
                _explorer.Unregister(Registered(handle));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task ApplyAsync(CloudSnapshot snapshot, CloudFilesCallbacks callbacks, CancellationToken token)
    {
        callbacks.ReportStatus(ProviderStatus.PopulateNamespace);
        try
        {
            using var guard = new RootGuard();
            var handle = guard.Open(_path, create: false, token);
            await callbacks.Transfers.RefreshAsync(_identity, snapshot, prepared =>
            {
                RequireRegistration(handle);
                return Apply(prepared, token);
            }, token).ConfigureAwait(false);
            // 先应用访问权限变化。即使导航入口修复失败，也不能继续用上次快照下载已受限文件。
            await _explorer.EnsureAsync(true, token).ConfigureAwait(false);
            callbacks.ReportStatus(ProviderStatus.Idle);
        }
        catch (OperationCanceledException)
        {
            callbacks.ReportStatus(ProviderStatus.Idle);
            throw;
        }
        catch
        {
            callbacks.ReportStatus(ProviderStatus.Error);
            throw;
        }
    }

    private Dictionary<long, Entry> Apply(CloudFilesSnapshot snapshot, CancellationToken token)
    {
        // 先完整检查，包括隐藏文件和快照外的内容，再按父子顺序提交。中断时已创建的占位符下次可复用。
        InspectTree(snapshot, token);
        var files = new Dictionary<long, Entry>();
        ApplyTree(snapshot.Children, files, token);
        // 预检按父到子记录，清理时先移除子项，最后处理空目录。
        for (var i = snapshot.Removed.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var (path, id) = snapshot.Removed[i];
            RemoveOnlineOnly(path, id);
        }
        token.ThrowIfCancellationRequested();
        return files;
    }

    internal async Task OpenFolderAsync(CancellationToken token)
    {
        using var guard = new RootGuard();
        RequireRegistration(guard.Open(_path, create: false, token));
        var shellPath = await _explorer.EnsureAsync(true, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try
        {
            // 通过命名空间打开，地址栏和导航窗格都以「小米云盘」为根。
            Open(shellPath);
        }
        catch (Win32Exception)
        {
            // Shell 尚未识别刚注册的节点时仍可浏览已核验的本地目录。
            token.ThrowIfCancellationRequested();
            Open(_path);
        }

        static void Open(string target) =>
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
    }

    internal async Task UnregisterAsync()
    {
        using var guard = new RootGuard();
        var handle = guard.Open(_path, create: false, CancellationToken.None);
        var registered = Registered(handle);
        if (registered)
        {
            // 注销同步根会移除未完整下载的占位符，必须先确认整棵树的归属和同步状态。
            var receipt = new CloudFilesReceipt(_fileId);
            InspectTree(null, CancellationToken.None, save: receipt);
            if (receipt.Items.Count > 0)
                await _store.SaveAsync(receipt, CancellationToken.None).ConfigureAwait(false);
            else
                _store.Delete();
            RequireRegistration(handle);
        }
        _explorer.Unregister(registered);
    }

    private void RequireRegistration(SafeFileHandle handle)
    {
        if (!Registered(handle))
            throw new CloudFolderException("云盘目录的注册已失效，请重新连接。");
    }

    private unsafe bool Registered(SafeFileHandle handle)
    {
        var local = InspectHandle(handle, _path, allowCloud: true);
        if (!local.IsDirectory || local.FileId != _fileId)
            throw Conflict(_path);

        var result = CfGetSyncRootInfoByHandle(handle, StandardInfo, out var info, (uint)sizeof(RootInfo),
            out var returned);
        if (result is NotUnderSyncRoot or NotCloudSyncRoot or NotCloudFile &&
            (local.Attributes & FileAttributes.ReparsePoint) == 0)
            return false;
        if (result < 0 || returned < 1056 + RootIdentityLength || info.IdentityLength != RootIdentityLength ||
            info.FileId != _fileId || info.Hydration != FullHydration || info.Population != AlwaysFullPopulation ||
            info.HardLink != 0 || !new ReadOnlySpan<byte>(info.Identity, RootIdentityLength).SequenceEqual(_identity))
            throw new CloudFolderException("目录已属于其他同步根、账号或无法确认归属，请选择其他空目录。");
        return true;
    }

    internal static bool IsThumbnail(string path, FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
        Path.GetFileName(path).Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);

    // 预检和写入共用深度优先遍历。仅保留从根到当前条目的句柄，避免深层目录耗尽调用栈。
    private static void WalkTree<T>(IEnumerable<T> roots, Func<T, SafeFileHandle> open,
        Func<T, SafeFileHandle, IEnumerable<T>?> visit, CancellationToken token)
    {
        var pending = new Stack<(T Item, int Depth)>();
        var handles = new Stack<SafeFileHandle>();
        try
        {
            Push(roots, 0);
            while (pending.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                while (handles.Count > next.Depth) handles.Pop().Dispose();
                var handle = open(next.Item);
                handles.Push(handle);
                if (visit(next.Item, handle) is { } children) Push(children, next.Depth + 1);
            }
        }
        finally
        {
            while (handles.TryPop(out var handle)) handle.Dispose();
        }

        void Push(IEnumerable<T> entries, int depth)
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                pending.Push((entry, depth));
            }
        }
    }

    private unsafe void InspectTree(CloudFilesSnapshot? snapshot, CancellationToken token,
        bool registered = true, CloudFilesReceipt? save = null)
    {
        IEnumerable<string> Children(string parent) =>
            Directory.EnumerateFileSystemEntries(Path.Join(_path, parent))
                .Select(path => Path.Join(parent, Path.GetFileName(path)));

        WalkTree(Children(""), child => OpenHandle(Path.Join(_path, child), relative: child), Inspect, token);

        IEnumerable<string>? Inspect(string child, SafeFileHandle handle)
        {
            var local = InspectHandle(handle, child, allowCloud: registered);
            if (IsThumbnail(child, local.Attributes) && snapshot?.ByPath.ContainsKey(child) != true)
                return null;
            PlaceholderInfo info = default;
            var placeholder = registered && TryInspectPlaceholder(handle, child, local, out info, removing: save != null);
            ReadOnlySpan<byte> identity = default;
            if (placeholder)
            {
                identity = new ReadOnlySpan<byte>(info.Identity, FileIdentityLength);
                if (save != null && info.InSync == 1 && info.ModifiedSize == 0 &&
                    (local.IsDirectory || local.Size == 0 || info.OnDiskSize > 0))
                    save.Record(local.FileId, child, local.IsDirectory, identity);
            }
            else if (save == null)
            {
                if (!local.IsDirectory && local.Links != 1) throw Conflict(child);
                identity = _receipt.Require(local.FileId, child, local.IsDirectory).Identity;
            }
            else if (_receipt.Items.TryGetValue(local.FileId, out var existing))
            {
                // 首次 Apply 可能中途失败，保留未重新绑定的旧凭据。普通外部文件不参与转换。
                save.Items.Add(local.FileId, existing);
            }
            if (snapshot != null)
            {
                if (!snapshot.ByPath.TryGetValue(child, out var entry))
                {
                    if (!snapshot.PreserveMissing(child, local.IsDirectory, identity))
                    {
                        if (!placeholder || !CanRemove(child, local.IsDirectory, identity, info, IsFullyPresent(handle)))
                            throw new CloudFolderException($"云端已移除或重命名「{DisplayPath(child)}」，本地内容已保留。请先移出该条目再刷新。");
                        snapshot.Removed.Add((child, local.FileId));
                    }
                    return local.IsDirectory ? Children(child) : null;
                }
                if (child != entry.Path ||
                    entry.Item.IsFolder != local.IsDirectory || entry.ExistingId.HasValue)
                    throw Conflict(child);
                entry.ExistingId = local.FileId;
                entry.Reattach = !placeholder;
                if (placeholder)
                    entry.Update = NeedsUpdate(entry, identity, local.Size, info.OnDiskSize, info.PinState);
                else
                {
                    using var reader = OpenHandle(Path.Join(_path, child), read: true, relative: child);
                    var actual = InspectHandle(reader, child, allowCloud: false);
                    if (actual.FileId != local.FileId) throw Conflict(child);
                    _receipt.Verify(actual.FileId, entry, actual.Size, reader, token);
                }
            }
            return local.IsDirectory ? Children(child) : null;
        }
    }

    private unsafe bool TryInspectPlaceholder(SafeFileHandle handle, string path, HandleInfo local,
        out PlaceholderInfo info, bool removing = false)
    {
        var result = CfGetPlaceholderInfo(handle, StandardInfo, out info, (uint)sizeof(PlaceholderInfo),
            out var returned);
        if (result == NotCloudFile && (local.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        fixed (byte* identity = info.Identity)
        {
            if (result < 0 || returned < 60 + FileIdentityLength || info.IdentityLength != FileIdentityLength ||
                info.RootFileId != _fileId || local.FileId != info.FileId || (!local.IsDirectory && local.Links != 1) ||
                !new ReadOnlySpan<byte>(identity, RootIdentityLength).SequenceEqual(_identity))
                throw Conflict(path);
        }
        if (info.InSync != 1 || info.ModifiedSize != 0)
        {
            // 已完整落地的本地修改只随注销转为普通文件，不能把此内容登记为可自动重连的版本。
            if (!removing || !IsFullyPresent(handle)) throw Conflict(path);
        }
        return true;
    }

    private static unsafe bool IsFullyPresent(SafeFileHandle handle)
    {
        const uint partial = 0x10;
        const int fileAttributeTagInfo = 9;
        if (GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var tag, (uint)sizeof(TagInfo)) == 0)
            throw new CloudFolderException("无法确认文件是否完整下载，请关闭正在使用该文件的程序后重试。");
        var state = CfGetPlaceholderStateFromAttributeTag((uint)tag.Attributes, tag.ReparseTag);
        if (state == uint.MaxValue || (state & 1) == 0)
            throw new CloudFolderException("无法确认占位符状态，请重新连接云盘。");
        return (state & partial) == 0;
    }

    private unsafe void RemoveOnlineOnly(string child, long expectedId)
    {
        // 目录子项先于目录自身执行。逐级防止链接跳转，删除只作用于重新检查过的同一个句柄。
        using var parents = new RootGuard();
        var path = _path;
        var parts = child.Split('\\');
        for (var index = 0; index < parts.Length - 1; index++)
        {
            path = Path.Join(path, parts[index]);
            var parent = parents.Hold(path);
            var directory = InspectHandle(parent, path, allowCloud: true);
            if (!directory.IsDirectory || !TryInspectPlaceholder(parent, path, directory, out _))
                throw Conflict(path);
        }

        using var handle = OpenHandle(Path.Join(_path, child), remove: true, relative: child);
        var local = InspectHandle(handle, child, allowCloud: true);
        if (local.FileId != expectedId || !TryInspectPlaceholder(handle, child, local, out var info) ||
            !CanRemove(child, local.IsDirectory, new ReadOnlySpan<byte>(info.Identity, FileIdentityLength),
                info, IsFullyPresent(handle)) || !HasOnlyDefaultStream(handle, local.IsDirectory))
            throw Conflict(child);

        const int fileDispositionInfo = 4;
        if (SetFileInformationByHandle(handle, fileDispositionInfo, 1, sizeof(int)) == 0)
            throw new CloudFolderException($"无法移除云端已删除的占位符「{DisplayPath(child)}」。请关闭占用该项目的程序后重试。");
    }

    private static unsafe bool HasOnlyDefaultStream(SafeFileHandle handle, bool directory)
    {
        const int fileStreamInfo = 7;
        const int errorHandleEof = 38;
        const int capacity = 512;
        byte* stream = stackalloc byte[capacity];
        new Span<byte>(stream, capacity).Clear();
        if (GetStreamInfo(handle, fileStreamInfo, stream, capacity) == 0)
            return directory && Marshal.GetLastPInvokeError() == errorHandleEof;
        // FILE_STREAM_INFO 的 NextEntryOffset 为零，流名长度以字节为单位。
        const string unnamed = "::$DATA";
        if (directory && *(uint*)stream == 0 && *(uint*)(stream + 4) == 0) return true;
        return *(uint*)stream == 0 && *(uint*)(stream + 4) == unnamed.Length * sizeof(char) &&
            new ReadOnlySpan<char>(stream + 24, unnamed.Length).SequenceEqual(unnamed);
    }

    private unsafe void ApplyTree(List<Entry> children, Dictionary<long, Entry> files, CancellationToken token)
    {
        WalkTree(children, Open, ApplyEntry, token);

        SafeFileHandle Open(Entry entry)
        {
            var path = Path.Join(_path, entry.Path);
            if (!entry.ExistingId.HasValue)
                Create(Path.GetDirectoryName(path)!, entry);

            return OpenHandle(path, update: entry.Update || entry.Reattach, read: entry.Reattach,
                directory: entry.Item.IsFolder, relative: entry.Path);
        }

        IEnumerable<Entry>? ApplyEntry(Entry entry, SafeFileHandle handle)
        {
            var local = InspectHandle(handle, entry.Path, allowCloud: !entry.Reattach);
            if ((entry.ExistingId.HasValue && local.FileId != entry.ExistingId) || local.IsDirectory != entry.Item.IsFolder)
                throw Conflict(entry.Path);

            if (entry.Reattach)
            {
                // 与预检相同的文件，在同一个独占句柄上重新校验内容并绑定，不执行脱水。
                if (!local.IsDirectory && local.Links != 1) throw Conflict(entry.Path);
                _receipt.Verify(local.FileId, entry, local.Size, handle, token);
                token.ThrowIfCancellationRequested();
                const uint convertMarkInSync = 1;
                fixed (byte* identity = entry.Identity)
                    if (CfConvertToPlaceholder(handle, identity, FileIdentityLength, convertMarkInSync, 0, 0) < 0)
                        throw new CloudFolderException($"无法关联「{DisplayPath(entry.Path)}」。请关闭占用该项目的程序，或将其移出云盘后重试。");
            }
            if (!TryInspectPlaceholder(handle, entry.Path, local, out var info)) throw Conflict(entry.Path);
            var update = NeedsUpdate(entry, new ReadOnlySpan<byte>(info.Identity, FileIdentityLength),
                local.Size, info.OnDiskSize, info.PinState);
            if (update)
            {
                if (!entry.Update || IsFullyPresent(handle)) throw Conflict(entry.Path);
                // 独占句柄下再次确认无落地内容；VERIFY_IN_SYNC 由筛选器原子检查。
                var metadata = MakeMetadata(entry.Item);
                fixed (byte* identity = entry.Identity)
                    if (CfUpdatePlaceholder(handle, metadata, identity, FileIdentityLength,
                        0, 0, UpdateVerifyAndMarkInSync, 0, 0) < 0)
                        throw new CloudFolderException($"无法更新「{DisplayPath(entry.Path)}」。请关闭占用该项目的程序，检查本地改动后刷新。");
            }
            if (local.IsDirectory) return entry.Children;
            files.Add(local.FileId, entry);
            return null;
        }
    }

    private static Metadata MakeMetadata(CloudItem item)
    {
        var time = item.Modified is { } modified && modified >= DateTimeOffset.FromFileTime(0)
            ? modified.ToFileTime() : DateTimeOffset.UtcNow.ToFileTime();
        return new Metadata
        {
            Created = time,
            Written = time,
            Accessed = time,
            Changed = time,
            Attributes = item.IsFolder ? FileAttributes.Directory : FileAttributes.Normal,
            Size = item.IsFolder ? 0 : item.Size
        };
    }

    private static unsafe void Create(string directory, Entry entry)
    {
        fixed (char* name = Path.GetFileName(entry.Path))
        fixed (byte* identity = entry.Identity)
        {
            var placeholder = new Placeholder
            {
                Name = name,
                Metadata = MakeMetadata(entry.Item),
                Identity = identity,
                IdentityLength = FileIdentityLength,
                Flags = MarkInSync | (entry.Item.IsFolder ? DisableOnDemandPopulation : 0)
            };
            // 不设置 SUPERSEDE，即使检查后出现同名文件也只能失败。
            var result = CfCreatePlaceholders(directory, ref placeholder, 1, CreateStopOnError, out var count);
            if (result < 0 || placeholder.Result < 0 || count != 1)
                throw new CloudFolderException($"无法创建「{DisplayPath(entry.Path)}」。请检查同名文件、目录权限和可用磁盘空间。");
        }
    }

    private static SafeFileHandle OpenHandle(string path, bool update = false, bool read = false, bool directory = false,
        bool remove = false, string? relative = null)
    {
        const uint readAttributes = 0x80;
        const uint writeData = 2;
        const uint readData = 1;
        const uint deleteAccess = 0x10000;
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        var access = readAttributes | (update ? writeData : 0) | (read ? readData : 0) | (remove ? deleteAccess : 0);
        // 系统索引和预览可能短暂持有只读句柄。移除旧占位符仍排除写入者和并发重命名。
        var share = remove ? FileShare.Read : update && !directory ? FileShare.None : FileShare.ReadWrite;
        var handle = CreateFile(@"\\?\" + path, access, share, 0, FileMode.Open,
            backupSemantics | openReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new CloudFolderException($"无法打开「{DisplayPath(relative ?? path)}」（Windows 错误 {error}）。请检查目录权限，关闭占用文件的程序后重试。");
    }

    private static unsafe HandleInfo InspectHandle(SafeFileHandle handle, string path, bool allowCloud)
    {
        const int fileAttributeTagInfo = 9;
        const uint cloudTag = 0x9000001A;
        const uint cloudMask = 0x0000F000;
        if (GetFileInformationByHandle(handle, out var info) == 0 ||
            GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var tag, (uint)sizeof(TagInfo)) == 0)
            throw new CloudFolderException($"无法检查「{DisplayPath(path)}」。请确认文件仍在并且有访问权限。");
        if (((tag.Attributes & FileAttributes.ReparsePoint) != 0 || tag.ReparseTag != 0) &&
            (!allowCloud || (tag.ReparseTag & ~cloudMask) != cloudTag))
            throw new CloudFolderException($"「{DisplayPath(path)}」包含链接或其他同步目录。请选择普通的本地文件夹。");
        return info;
    }

    // 逐层打开且不共享 DELETE。所有祖先和当前访问的占位目录都在使用期间保持句柄。
    private sealed class RootGuard : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        public SafeFileHandle Hold(string path)
        {
            var handle = OpenHandle(path);
            _handles.Add(handle);
            return handle;
        }

        public SafeFileHandle Open(string path, bool create, CancellationToken token)
        {
            var drive = new DriveInfo(path[..3]);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new CloudFolderException("请选择本地 NTFS 磁盘上的云盘目录。");

            var current = path[..3];
            foreach (var part in path[3..].Split('\\'))
            {
                token.ThrowIfCancellationRequested();
                var parent = Hold(current);
                if (!InspectHandle(parent, current, allowCloud: false).IsDirectory)
                    throw Conflict(current);
                current = Path.Combine(current, part);
            }
            if (create)
            {
                try { Directory.CreateDirectory(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new CloudFolderException("无法创建云盘目录。请检查同名文件和目录权限，或选择其他空目录。");
                }
            }
            return Hold(path);
        }

        public void Dispose()
        {
            foreach (var handle in _handles)
                handle.Dispose();
        }
    }
}
