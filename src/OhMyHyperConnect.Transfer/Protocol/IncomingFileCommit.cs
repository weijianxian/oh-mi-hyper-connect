using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>在写入句柄关闭前保留已校验的文件对象，按同一对象提交并核实最终路径。</summary>
internal sealed class IncomingFileCommit : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint OpenReparsePoint = 0x00200000;
    private readonly SafeFileHandle _handle;
    private readonly FileSourceStamp _stamp;

    private IncomingFileCommit(SafeFileHandle handle, FileSourceStamp stamp)
    {
        _handle = handle;
        _stamp = stamp;
    }

    internal static SafeFileHandle? Retain(SafeFileHandle writer)
    {
        if (!OperatingSystem.IsWindows() || ReadStamp(writer) is not { } written) return null;
        // FileSourceStamp 与宿主共用 64 位索引，不能截断 ReFS 等卷的 128 位文件标识。
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(writer, fileIdInfo, out var id, (uint)Marshal.SizeOf<FileIdInfo>()) ||
            id.High != 0 || id.Low != written.Index) return null;

        // 只请求属性访问。写入句柄关闭后才能取得最终写入时间，期间始终引用同一对象。
        var retained = ReOpenFile(writer, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);
        if (!retained.IsInvalid && ReadStamp(retained) == written) return retained;
        retained.Dispose();
        return null;
    }

    internal static IncomingFileCommit? TryOpen(SafeFileHandle? verified, string temporary, long length)
    {
        if (verified == null) return null;
        const uint genericRead = 0x80000000, delete = 0x10000;
        var handle = ReOpenFile(verified, genericRead | delete, FileShare.Read, OpenReparsePoint);
        if (!handle.IsInvalid && ReadStamp(verified) is { } stamp && stamp.Length == length &&
            ReadStamp(handle) == stamp && MatchesPath(handle, temporary))
            return new IncomingFileCommit(handle, stamp);
        handle.Dispose();
        return null;
    }

    internal bool TryRename(string target, CancellationToken token, out bool conflict)
    {
        // FILE_RENAME_INFO 的覆盖标记和根句柄均为零，文件名紧跟 UTF-16 字节数。
        const int fileRenameInfo = 3;
        var name = MemoryMarshal.AsBytes(NativePath(target).AsSpan());
        var lengthOffset = 2 * IntPtr.Size;
        var buffer = new byte[lengthOffset + 8 + name.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(lengthOffset), name.Length);
        name.CopyTo(buffer.AsSpan(lengthOffset + sizeof(int)));
        token.ThrowIfCancellationRequested();
        var renamed = SetFileInformationByHandle(_handle, fileRenameInfo, buffer, (uint)buffer.Length);
        conflict = !renamed && (Marshal.GetLastPInvokeError() is 80 or 183 || Path.Exists(target));
        return renamed;
    }

    // 重命名成功即已提交。无法确认最终归属时仍上报实际路径，只省略可供再次使用的身份。
    internal ReceivedFile? Receipt(string target, TransferFile original)
    {
        // 保持提交句柄，按实际目标名另开属性句柄，核对整个解析路径及文件身份。
        using var final = CreateFile(NativePath(target), ReadAttributes, FileShare.Read | FileShare.Delete,
            0, FileMode.Open, OpenReparsePoint, 0);
        if (final.IsInvalid || ReadStamp(_handle) != _stamp || ReadStamp(final) != _stamp ||
            !MatchesPath(final, target)) return null;
        return new ReceivedFile(target, original, _stamp);
    }

    private static FileSourceStamp? ReadStamp(SafeFileHandle handle)
    {
        const FileAttributes invalid = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & invalid) != 0 ||
            info.Links != 1 || info.Volume == 0 || info.SizeHigh > int.MaxValue ||
            info.Created <= 0 || info.LastWrite <= 0) return null;
        var index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        if (index == 0) return null;
        return new FileSourceStamp(info.Volume, index, ((long)info.SizeHigh << 32) | info.SizeLow,
            info.Created, info.LastWrite);
    }

    private static bool MatchesPath(SafeFileHandle handle, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        var expected = NativePath(path);
        var buffer = new StringBuilder(expected.Length + 1);
        var length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
        return length == expected.Length && string.Equals(buffer.ToString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string NativePath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint size);
}
