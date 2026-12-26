using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SMBLibrary;
using SMBLibrary.Client;
using Attributes = SMBLibrary.FileAttributes;

namespace SmbReader;

// 只读 SMB2 客户端。标准输入每帧为小端 Int32 长度和 UTF-8 JSON。
// 输出为带长度的目录项 JSON 或文件块。0 表示命令完成，负值表示错误。
internal static class Program
{
    private static int Main()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
        try
        {
            using var input = new BinaryReader(Console.OpenStandardInput());
            using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput(), 65536));
            using var client = new ShareClient();
            while (true)
            {
                var size = input.ReadInt32();
                if (size is <= 0 or > 65536) return 1;
                var request = new byte[size];
                try
                {
                    input.BaseStream.ReadExactly(request);
                    using var document = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 4 });
                    client.Run(document.RootElement, output);
                    output.Write(0);
                }
                catch (ShareError error) { output.Write(error.Code); }
                catch (Exception)
                {
                    output.Write(-1);
                    return 1;
                }
                finally { CryptographicOperations.ZeroMemory(request); }
                output.Flush();
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 1; }
    }
}

internal sealed class ShareError(int code) : Exception
{
    internal int Code { get; } = code;
}

internal sealed class ShareClient() : SMB2Client(8000, enableSMB311Support: true, resolveDfsNamespace: false), IDisposable
{
    private const Attributes Excluded = Attributes.ReparsePoint | Attributes.Hidden | Attributes.System;
    private static readonly char[] InvalidName = Path.GetInvalidFileNameChars();
    private SMB2FileStore? _store;
    private string? _share;

    private SMB2FileStore Store => _store ?? throw new InvalidOperationException();

    internal void Run(JsonElement request, BinaryWriter output)
    {
        string? command = request.GetProperty("command").GetString();
        if (command == "connect")
        {
            var address = IPAddress.Parse(request.GetProperty("address").GetString()!);
            var port = request.GetProperty("port").GetUInt16();
            string user = request.GetProperty("user").GetString()!;
            string password = request.GetProperty("password").GetString()!;
            if (IsConnected || port == 0 || string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
                throw new InvalidDataException();
            if (!Connect(address, SMBTransportType.DirectTCPTransport, port)) throw new ShareError(-6);
            if (Login("", user, password) != NTStatus.STATUS_SUCCESS) throw new ShareError(-5);
            return;
        }

        if (!IsConnected) throw new ShareError(-6);
        string share = request.GetProperty("share").GetString()!;
        string path = request.GetProperty("path").GetString()!;
        if (!ValidName(share) || share.EndsWith('$') || path.Length > 4096) throw new InvalidDataException();
        if (_share != share)
        {
            var store = TreeConnect(share, out var status);
            Check(status);
            if (store is not SMB2FileStore next) throw new ShareError(-2);
            var previous = _store;
            _store = next;
            _share = share;
            previous?.Disconnect();
        }

        string[] parts = path.Length == 0 ? [] : path.Split('/');
        if (parts.Length > 128 || !parts.All(ValidName)) throw new InvalidDataException();
        // 即使用户从分类或搜索结果直接进入深层路径，也逐段拒绝链接及隐藏目录。
        for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
        {
            var parent = Open(path[..i], directory: true);
            try { CheckDirectory(parent); }
            finally { Store.CloseFile(parent); }
        }
        switch (command)
        {
            case "open" when parts.Length == 0:
                break;
            case "list":
                List(path, output);
                break;
            case "read" when parts.Length > 0:
                long size = request.GetProperty("size").GetInt64();
                var time = request.GetProperty("modified");
                Read(path, size, time.ValueKind == JsonValueKind.Null ? null : time.GetInt64(), output);
                break;
            default: throw new InvalidDataException();
        }
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
        name[0] != '.' && name[^1] is not (' ' or '.') && name.IndexOfAny(InvalidName) < 0;

    private void List(string path, BinaryWriter output)
    {
        var handle = Open(path, directory: true);
        try
        {
            CheckDirectory(handle);
            var result = Store.QueryDirectory(out var rows, handle, "*", FileInformationClass.FileDirectoryInformation);
            if (result != NTStatus.STATUS_NO_MORE_FILES) Check(result);
            if (rows.Count > 100_002) throw new ShareError(-4);
            foreach (var item in rows)
            {
                if (item is not FileDirectoryInformation row) throw new InvalidDataException();
                if (row.FileName is "." or "..") continue;
                bool directory = (row.FileAttributes & Attributes.Directory) != 0;
                bool blocked = (row.FileAttributes & Excluded) != 0 || !ValidName(row.FileName);
                byte[] data = blocked ? "null"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Name = row.FileName,
                    Folder = directory,
                    Size = directory ? 0 : row.EndOfFile,
                    Modified = row.LastWriteTime == default ? (DateTimeOffset?)null : new DateTimeOffset(row.LastWriteTime)
                });
                output.Write(data.Length);
                output.Write(data);
            }
        }
        finally { Store.CloseFile(handle); }
    }

    private void Read(string path, long size, long? modified, BinaryWriter output)
    {
        int blockSize = (int)Math.Min(MaxReadSize, 65536u);
        if (size < 0 || blockSize == 0) throw new InvalidDataException();
        object handle = Open(path, directory: false);
        try
        {
            var stamp = VerifyFile(handle, size, modified);
            long offset = 0;
            while (offset < size)
            {
                int length = (int)Math.Min(blockSize, size - offset);
                Check(Store.ReadFile(out var data, handle, offset, length));
                if (data == null || data.Length == 0 || data.Length > length) throw new ShareError(-3);
                output.Write(data.Length);
                output.Write(data);
                offset += data.Length;
            }
            if (VerifyFile(handle, size, modified) != stamp) throw new ShareError(-3);
        }
        finally { Store.CloseFile(handle); }
    }

    private object Open(string path, bool directory)
    {
        var mode = directory ? CreateOptions.FILE_DIRECTORY_FILE : CreateOptions.FILE_NON_DIRECTORY_FILE;
        var access = directory ? ShareAccess.Read | ShareAccess.Write : ShareAccess.Read;
        Check(Store.CreateFile(out object handle, out _, path.Replace('/', '\\'), AccessMask.GENERIC_READ,
            directory ? Attributes.Directory : Attributes.Normal, access, CreateDisposition.FILE_OPEN,
            mode | CreateOptions.FILE_OPEN_REPARSE_POINT, null));
        return handle;
    }

    private void CheckDirectory(object handle)
    {
        Check(Store.GetFileInformation(out var info, handle, FileInformationClass.FileBasicInformation));
        if (info is not FileBasicInformation folder ||
            (folder.FileAttributes & (Excluded | Attributes.Directory)) != Attributes.Directory)
            throw new ShareError(-2);
    }

    private DateTime? VerifyFile(object handle, long size, long? modified)
    {
        Check(Store.GetFileInformation(out var info, handle, FileInformationClass.FileAllInformation));
        if (info is not FileAllInformation file || file.StandardInformation.Directory ||
            file.StandardInformation.DeletePending || file.StandardInformation.EndOfFile != size ||
            (file.BasicInformation.FileAttributes & Excluded) != 0)
            throw new ShareError(-3);
        var stamp = file.BasicInformation.LastWriteTime.Time;
        if (modified is { } expected && stamp is { } time && new DateTimeOffset(time).ToUnixTimeSeconds() != expected)
            throw new ShareError(-3);
        return stamp;
    }

    private static void Check(NTStatus status)
    {
        if (status == NTStatus.STATUS_SUCCESS) return;
        throw new ShareError(status switch
        {
            NTStatus.STATUS_ACCESS_DENIED => -2,
            NTStatus.STATUS_IO_TIMEOUT or NTStatus.STATUS_NETWORK_NAME_DELETED or NTStatus.STATUS_USER_SESSION_DELETED => -6,
            _ => -1
        });
    }

    public void Dispose()
    {
        try { Disconnect(); }
        catch (Exception) { }
    }
}
