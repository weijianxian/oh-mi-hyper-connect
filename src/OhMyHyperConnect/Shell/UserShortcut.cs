using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Shell;

/// <summary>只管理当前 Windows 用户、指向当前程序且参数匹配的快捷方式。</summary>
internal sealed class UserShortcut(Environment.SpecialFolder folder, string argument)
{
    internal const string LoginArgument = "--startup";
    internal const string SendArgument = "--send-to";
    internal static readonly UserShortcut Login = new(Environment.SpecialFolder.Startup, LoginArgument);
    internal static readonly UserShortcut SendTo = new(Environment.SpecialFolder.SendTo, SendArgument);

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint Delete = 0x10000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int MaxLinkBytes = 1024 * 1024;
    private static string Executable => Environment.ProcessPath ?? throw new IOException();

    private string GetPath(bool create)
    {
        var directory = Environment.GetFolderPath(folder, create
            ? Environment.SpecialFolderOption.Create : Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(directory)) throw new IOException();
        return Path.Combine(directory, "Oh My Hyper Connect.lnk");
    }

    internal bool IsEnabled()
    {
        var path = GetPath(create: false);
        if (!File.Exists(path)) return false;
        using var files = new FileSendSources();
        files.HoldParents(path, CancellationToken.None);
        using var handle = CreateFileW(path, GenericRead, FileShare.Read, 0, FileMode.Open, OpenReparsePoint, 0);
        Verify(handle, Executable);
        return true;
    }

    // 通过同一已锁定句柄读取原始链接。Shell 不按路径重新打开，也不会查找已移动的目标。
    private void Verify(SafeFileHandle handle, string expected, Action<IShellLink>? onVerified = null)
    {
        const FileAttributes invalid = FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & invalid) != 0 || info.Links != 1) throw new IOException();
        var length = RandomAccess.GetLength(handle);
        if (length is <= 0 or > MaxLinkBytes) throw new InvalidDataException();
        var data = new byte[(int)length];
        if (RandomAccess.Read(handle, data, 0) != length) throw new EndOfStreamException();

        var link = (IShellLink)new ShellLink();
        try
        {
            var stream = SHCreateMemStream(data, (uint)data.Length) ?? throw new IOException();
            try { ((IPersistStream)link).Load(stream); }
            finally { Marshal.ReleaseComObject(stream); }
            var target = new StringBuilder(260);
            var arguments = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, 0, 4); // SLGP_RAWPATH
            link.GetArguments(arguments, arguments.Capacity);
            if (expected.Length >= target.Capacity ||
                !string.Equals(target.ToString(), expected, StringComparison.OrdinalIgnoreCase) ||
                arguments.ToString() != argument) throw new IOException();
            onVerified?.Invoke(link);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    internal void Migrate(string previous)
    {
        var path = GetPath(create: false);
        if (!File.Exists(path)) return;
        using var files = new FileSendSources();
        files.HoldParents(path, CancellationToken.None);
        using var transaction = ShellTransaction.Begin();
        // 事务只打开已有文件，不截断。核验和改写锁定同一对象，目录或卷不支持事务时保留原件。
        using (var handle = CreateFileTransactedW(path, GenericRead | GenericWrite, FileShare.Read, 0,
                   FileMode.Open, OpenReparsePoint, 0, transaction, 0, 0))
        {
            Verify(handle, previous, link =>
            {
                // 旧版写入的工作目录是旧程序所在目录。只改路径，保留链接的其他设置。
                var directory = new StringBuilder(260);
                link.GetWorkingDirectory(directory, directory.Capacity);
                if (!string.Equals(Path.TrimEndingDirectorySeparator(directory.ToString()),
                    Path.GetDirectoryName(previous), StringComparison.OrdinalIgnoreCase)) throw new IOException();
                var data = Serialize(link);
                RandomAccess.Write(handle, data, 0);
                RandomAccess.SetLength(handle, data.Length);
            });
            Verify(handle, Executable);
        }
        ShellTransaction.Commit(transaction);
    }

    internal void SetEnabled(bool enabled)
    {
        var path = GetPath(enabled);
        if (enabled && IsEnabled() || !enabled && !File.Exists(path)) return;
        using var files = new FileSendSources();
        files.HoldParents(path, CancellationToken.None);
        if (!enabled)
        {
            using var handle = CreateFileW(path, GenericRead | Delete, FileShare.Read, 0,
                FileMode.Open, OpenReparsePoint, 0);
            Verify(handle, Executable);
            const int fileDispositionInfo = 4;
            if (!SetFileInformationByHandle(handle, fileDispositionInfo, 1, sizeof(int))) throw new IOException();
            return;
        }

        files.HoldParents(Executable, CancellationToken.None);
        files.HoldFile(Executable);
        var link = (IShellLink)new ShellLink();
        byte[] data;
        try { data = Serialize(link); }
        finally { Marshal.ReleaseComObject(link); }

        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(data);
            }
            File.Move(temporary, path);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    private byte[] Serialize(IShellLink link)
    {
        if (Executable.Length >= 260) throw new PathTooLongException();
        link.SetPath(Executable);
        link.SetArguments(argument);
        link.SetWorkingDirectory(AppContext.BaseDirectory);
        var stream = SHCreateMemStream(null, 0) ?? throw new IOException();
        try
        {
            ((IPersistStream)link).Save(stream, false);
            stream.Stat(out var stat, 1);
            if (stat.cbSize is <= 0 or > MaxLinkBytes) throw new InvalidDataException();
            var data = new byte[(int)stat.cbSize];
            stream.Seek(0, 0, 0);
            IStream_Read(stream, data, (uint)data.Length);
            return data;
        }
        finally { Marshal.ReleaseComObject(stream); }
    }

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileTransactedW(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template, SafeFileHandle transaction, nint version, nint reserved);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, in int value, uint size);

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Interface)]
    private static extern IStream? SHCreateMemStream(byte[]? data, uint length);

    [DllImport("shlwapi.dll", ExactSpelling = true, PreserveSig = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void IStream_Read(IStream stream, [Out] byte[] data, uint length);

    [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistStream
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load(IStream stream);
        void Save(IStream stream, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);
        void GetSizeMax(out long size);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint data, uint flags);
        void GetIDList(out nint id);
        void SetIDList(nint id);
        void GetDescription(nint text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(nint path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
