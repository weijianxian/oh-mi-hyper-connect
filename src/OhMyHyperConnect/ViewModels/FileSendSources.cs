using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OhMyHyperConnect.ViewModels;

internal readonly record struct FileSourceStamp(uint Volume, ulong Index, long Length, long Created, long LastWrite);

/// <summary>逐层检查发送源。适配器按路径重新打开文件，发送结束前须阻止改名和替换。</summary>
internal sealed class FileSendSources : IDisposable, IAsyncDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

    internal void HoldParents(string path, CancellationToken token)
    {
        var parents = new Stack<string>();
        var parent = Path.GetDirectoryName(path);
        while (parent != null && !_directories.Contains(parent))
        {
            token.ThrowIfCancellationRequested();
            if (parents.Count == FileSelection.MaxDepth) throw FileSelection.TooDeep();
            parents.Push(parent);
            parent = Path.GetDirectoryName(parent);
        }
        foreach (var directory in parents)
        {
            token.ThrowIfCancellationRequested();
            HoldDirectory(directory);
        }
    }

    internal void HoldDirectory(string path)
    {
        if (_directories.Contains(path)) return;
        Open(path, directory: true);
        _directories.Add(path);
    }

    internal FileSourceStamp HoldFile(string path)
    {
        var info = Open(path, directory: false);
        return new FileSourceStamp(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.SizeHigh << 32) | info.SizeLow, info.Created, info.LastWrite);
    }

    internal void Verify(IReadOnlyList<FileItem> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            HoldParents(file.Path, token);
            if (HoldFile(file.Path) != file.Source)
                throw new FileSelectionException("待发送文件已更改，请移除后重新添加。");
        }
    }

    private HandleInfo Open(string path, bool directory)
    {
        if (_handles.Count == FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
        const uint openReparsePoint = 0x00200000;
        const uint backupSemantics = 0x02000000;
        const uint readAttributes = 0x80;
        const uint genericRead = 0x80000000;
        var nativePath = path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var flags = directory ? openReparsePoint | backupSemantics : openReparsePoint;
        var handle = CreateFile(nativePath, directory ? readAttributes : genericRead,
            directory ? FileShare.ReadWrite : FileShare.Read, 0, FileMode.Open,
            flags, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory || info.SizeHigh > int.MaxValue)
        {
            handle.Dispose();
            throw new IOException("文件不可读、已变更或包含重解析点。");
        }
        _handles.Add(handle);
        return info;
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; --i) _handles[i].Dispose();
        _handles.Clear();
        _directories.Clear();
    }

    public ValueTask DisposeAsync() => new(Task.Run(Dispose));

    // BY_HANDLE_FILE_INFORMATION 中的 FILETIME 按 DWORD 对齐。
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public long Created;
        public long LastAccess;
        public long LastWrite;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
}
