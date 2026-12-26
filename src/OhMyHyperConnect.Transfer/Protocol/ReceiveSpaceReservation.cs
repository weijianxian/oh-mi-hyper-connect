using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>同一进程的接收任务按实际卷共用未写入字节数，每批单独归还。</summary>
internal sealed class ReceiveSpaceReservation : IDisposable
{
    private const ulong FreeSpaceMargin = 64 * 1024 * 1024;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, long> Pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _volume;
    private long _remaining;
    private int _buffered;

    private ReceiveSpaceReservation(string volume, long bytes)
    {
        _volume = volume;
        _remaining = bytes;
    }

    internal static async Task<ReceiveSpaceReservation?> AcquireAsync(
        string directory, bool exclusiveBatch, long bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes == 0 || !OperatingSystem.IsWindows()) return null;

        // 独占新建的子目录禁止重解析，父目录也已持有句柄，可从父目录取得同一卷的身份。
        var target = exclusiveBatch ? Path.GetDirectoryName(directory)! : directory;
        var path = await Task.Run(() => ResolveDirectory(target), token).WaitAsync(token);
        var volume = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(volume)) throw new ReceiveSpaceException(checkFailed: true);
        var destination = exclusiveBatch ? Path.Join(path, Path.GetFileName(directory)) : path;

        var reservation = new ReceiveSpaceReservation(volume, bytes);
        long required;
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            var other = Pending.GetValueOrDefault(volume);
            if (bytes > long.MaxValue - other) throw new ReceiveSpaceException();
            required = other + bytes;
            Pending[volume] = required;
        }

        try
        {
            // 先登记再读可用量，后来的请求必然计入本批。查询期间其他批次写入或退出也不会
            // 用旧的可用量配上减少后的预留。慢速网络卷的查询不占用锁。
            var available = await ReadAvailableAsync();
            if (Insufficient(required, available))
            {
                // 查询间若已有其他批次落盘，旧预留可能与新读数重复计费。临界时再取一次成对读数。
                lock (Gate) required = Pending[volume];
                if (Insufficient(required, available) || Insufficient(required, await ReadAvailableAsync()))
                    throw new ReceiveSpaceException();
            }
            token.ThrowIfCancellationRequested();
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }

        Task<ulong?> ReadAvailableAsync() =>
            Task.Run(() => AvailableBytes(destination, exclusiveBatch ? path : null), token).WaitAsync(token);
    }

    private static bool Insufficient(long required, ulong? available) =>
        available is { } free && (ulong)required + FreeSpaceMargin > free;

    internal void Written(int count)
    {
        // IncomingFile 每块写入前重新定位，上一块已刷出。小于 FileStream 缓冲区的本块
        // 留到下一次定位或文件末尾的 FlushAsync 完成后再扣除。
        const int bufferSize = 64 * 1024;
        var written = (long)_buffered + count;
        _buffered = count < bufferSize ? count : 0;
        Release(written - _buffered);
    }

    internal void Flushed()
    {
        Release(_buffered);
        _buffered = 0;
    }

    public void Dispose() => Release(_remaining);

    private void Release(long count)
    {
        if (count == 0) return;
        lock (Gate)
        {
            count = Math.Min(count, _remaining);
            if (count == 0) return;
            _remaining -= count;
            var pending = Pending[_volume] - count;
            if (pending == 0) Pending.Remove(_volume);
            else Pending[_volume] = pending;
        }
    }

    private static string ResolveDirectory(string directory)
    {
        var path = Path.TrimEndingDirectorySeparator(directory);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

        // 跟随平铺目录的挂载点和目录链接。卷 GUID 统一不同盘符，网络盘退回实际共享路径。
        const uint backupSemantics = 0x02000000, volumeNameGuid = 1, fileNameOpened = 8;
        using var handle = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, backupSemantics, 0);
        if (handle.IsInvalid)
        {
            if (Unsupported(Marshal.GetLastPInvokeError())) return path;
            throw new ReceiveSpaceException(checkFailed: true);
        }
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, volumeNameGuid);
        if (length == 0)
            length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, fileNameOpened);
        if (length > 0 && length < buffer.Capacity) return buffer.ToString();
        if (length == 0 && Unsupported(Marshal.GetLastPInvokeError())) return path;
        throw new ReceiveSpaceException(checkFailed: true);
    }

    private static ulong? AvailableBytes(string path, string? batchParent)
    {
        if (!Path.EndsInDirectorySeparator(path)) path += '\\';
        if (GetDiskFreeSpaceEx(path, out var available, 0, 0)) return available;
        var error = Marshal.GetLastPInvokeError();
        // 仅当本批独占句柄阻止打开新目录时，改查同卷父目录。
        const int sharingViolation = 32;
        if (batchParent != null && error == sharingViolation) return AvailableBytes(batchParent, null);
        if (Unsupported(error)) return null;
        throw new ReceiveSpaceException(checkFailed: error is not (39 or 112 or 1295));
    }

    // ERROR_INVALID_FUNCTION、ERROR_NOT_SUPPORTED、ERROR_CALL_NOT_IMPLEMENTED。
    private static bool Unsupported(int error) => error is 1 or 50 or 120;

    internal static bool IsDiskFull(IOException error) =>
        unchecked((uint)error.HResult) is 0x80070027 or 0x80070070 or 0x8007050F;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong availableToCaller,
        nint totalBytes, nint totalFreeBytes);
}
