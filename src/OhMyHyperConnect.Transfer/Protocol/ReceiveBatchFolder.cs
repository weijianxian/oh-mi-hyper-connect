using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>确认后才创建，每批持有从根目录到新目录的句柄，直至接收结束。</summary>
internal sealed class ReceiveBatchFolder : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private readonly List<SafeFileHandle> _parents = [];
    private SafeFileHandle? _created;
    private bool _keep;

    private ReceiveBatchFolder() { }

    internal static ReceiveBatchFolder Create(string path, CancellationToken token)
    {
        var batch = new ReceiveBatchFolder();
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal) || Path.GetFullPath(path) != path)
                throw new ReceiveFolderException();

            var name = Path.GetFileName(path);
            if (name.Length is 0 or > 255 || name[^1] is ' ' or '.' ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ReceiveFolderException();

            // 与传输记录中复制文件的逐层检查一致，128 层包含本次新建的目录。
            const int maxDepth = 128;
            var parents = new Stack<string>();
            for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
            {
                token.ThrowIfCancellationRequested();
                if (parents.Count >= maxDepth - 1 || parent[^1] is ' ' or '.') throw new ReceiveFolderException();
                parents.Push(parent);
            }
            if (parents.Count == 0) throw new ReceiveFolderException();
            foreach (var parent in parents)
            {
                token.ThrowIfCancellationRequested();
                batch.HoldParent(parent);
            }

            token.ThrowIfCancellationRequested();
            batch._created = CreateChild(batch._parents[^1], name);
            CheckDirectory(batch._created);
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private void HoldParent(string path)
    {
        const uint traverse = 0x20, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var nativePath = path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFile(nativePath, ReadAttributes | traverse, FileShare.Read, 0, FileMode.Open,
            backupSemantics | openReparsePoint, 0);
        _parents.Add(handle);
        CheckDirectory(handle);
    }

    private static void CheckDirectory(SafeFileHandle handle)
    {
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if (handle.IsInvalid || (File.GetAttributes(handle) & mask) != FileAttributes.Directory)
            throw new ReceiveFolderException();
    }

    private static SafeFileHandle CreateChild(SafeFileHandle parent, string name)
    {
        // 相对已检查的父句柄用 FILE_CREATE 一次取得新目录及其删除权，消除创建后再打开的替换窗口。
        const uint caseInsensitive = 0x40, dontReparse = 0x1000;
        const uint deleteAccess = 0x10000, synchronize = 0x100000, synchronousIo = 0x20;
        const uint fileCreate = 2, fileCreated = 2, directoryFile = 1;
        var characters = GCHandle.Alloc(name, GCHandleType.Pinned);
        GCHandle nativeName = default;
        try
        {
            var length = checked((ushort)(name.Length * sizeof(char)));
            nativeName = GCHandle.Alloc(new UnicodeString
            {
                Length = length, MaximumLength = length, Buffer = characters.AddrOfPinnedObject()
            }, GCHandleType.Pinned);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = nativeName.AddrOfPinnedObject(),
                Attributes = caseInsensitive | dontReparse
            };
            var status = NtCreateFile(out var handle, ReadAttributes | deleteAccess | synchronize, in attributes,
                out var result, 0, 0, FileShare.None, fileCreate, directoryFile | synchronousIo, 0, 0);
            GC.KeepAlive(parent);
            if (status == 0 && !handle.IsInvalid && result.Information == fileCreated) return handle;
            handle.Dispose();
            throw new ReceiveFolderException();
        }
        finally
        {
            if (nativeName.IsAllocated) nativeName.Free();
            characters.Free();
        }
    }

    internal void Keep() => _keep = true;

    public void Dispose()
    {
        if (_created != null)
        {
            // 只按创建时的句柄请求删除。目录中若已有任意条目，系统拒绝删除。
            const int fileDispositionInfo = 4;
            if (!_keep) SetFileInformationByHandle(_created, fileDispositionInfo, 1, sizeof(int));
            _created.Dispose();
            _created = null;
        }
        for (var i = _parents.Count - 1; i >= 0; i--) _parents[i].Dispose();
        _parents.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, in ObjectAttributes attributes,
        out IoStatusBlock result, nint allocationSize, uint fileAttributes, FileShare share, uint disposition,
        uint options, nint extendedAttributes, uint extendedAttributesLength);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetFileInformationByHandle(SafeFileHandle handle, int kind, in int delete, uint size);
}
