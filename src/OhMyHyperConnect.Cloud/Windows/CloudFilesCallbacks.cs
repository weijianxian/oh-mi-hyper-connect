using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Cloud.CloudFilesNative;

namespace OhMyHyperConnect.Cloud;

internal sealed class CloudFilesCallbacks : ICloudTransferSink
{
    private readonly byte[] _identity;
    private long _rootFileId;
    private long _connection;
    private GCHandle _context;
    internal CloudFilesTransfers Transfers { get; }

    internal CloudFilesCallbacks(byte[] identity, Func<CloudItem, Stream, CancellationToken, Task> download)
    {
        _identity = identity;
        Transfers = new CloudFilesTransfers(download, this);
    }

    internal unsafe void Connect(string path, long rootFileId)
    {
        _rootFileId = rootFileId;
        var table = stackalloc CallbackRegistration[3];
        table[0] = new CallbackRegistration { Type = 0, Callback = &Fetch };
        table[1] = new CallbackRegistration { Type = 2, Callback = &Cancel };
        table[2] = new CallbackRegistration { Type = -1 };
        _context = GCHandle.Alloc(this);
        try
        {
            if (CfConnectSyncRoot(path, table, GCHandle.ToIntPtr(_context), BlockSelfImplicitHydration,
                out _connection) < 0)
                throw new CloudFolderException("无法连接云盘目录。请关闭其他正在使用该目录的同步程序后重试。");
        }
        catch
        {
            _context.Free();
            throw;
        }
    }

    // 状态通知仅用于 Shell 展示，失败时不能中断已经验证的文件交付。
    internal void ReportStatus(ProviderStatus status) => CfUpdateSyncProviderStatus(_connection, status);

    internal async Task DisconnectAsync()
    {
        await Transfers.StopAsync().ConfigureAwait(false);
        // CfDisconnectSyncRoot 返回前还可收到回调，失败时保留上下文以供重试。
        if (CfDisconnectSyncRoot(_connection) < 0)
            throw new CloudFolderException("无法断开云盘目录。请关闭正在使用云盘的程序后重试。");
        _context.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void Fetch(CallbackInfo* info, CallbackRange* range) => Dispatch(info, range, false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void Cancel(CallbackInfo* info, CallbackRange* range) => Dispatch(info, range, true);

    private static unsafe void Dispatch(CallbackInfo* info, CallbackRange* range, bool cancel)
    {
        CloudFilesCallbacks? session = null;
        CloudRequest request = default;
        CloudRange required = default;
        try
        {
            if (info == null || info->Size < 120 || info->Context == 0 || range == null ||
                range->Size < sizeof(CallbackRange))
                return;

            session = GCHandle.FromIntPtr(info->Context).Target as CloudFilesCallbacks;
            if (session == null || info->Connection != session._connection) return;
            request = new CloudRequest(info->Connection, info->Transfer,
                info->Size >= sizeof(CallbackInfo) ? info->Request : 0);
            required = CloudRange.Required(range->Offset, range->Length, info->FileSize);
            if (info->RootFileId != session._rootFileId || info->RootIdentity == null ||
                info->RootIdentityLength != session._identity.Length ||
                !new ReadOnlySpan<byte>(info->RootIdentity, session._identity.Length).SequenceEqual(session._identity))
            {
                if (!cancel) session.Transfers.Fail(request, required, CloudFileStatus.NotInSync);
                return;
            }
            if (cancel)
            {
                session.Transfers.Cancel(request, required, timedOut: (range->Flags & 1) != 0);
                return;
            }

            // 所有指针只在当前回调内使用。下载只从本次 Apply 的文件 ID 和完整版本标识解析。
            var identity = info->FileIdentity != null && info->FileIdentityLength == CloudFilesSnapshot.FileIdentityLength
                ? new ReadOnlySpan<byte>(info->FileIdentity, CloudFilesSnapshot.FileIdentityLength) : default;
            session.Transfers.Fetch(request, info->FileId, info->FileSize, identity, required);
        }
        catch (Exception)
        {
            if (!cancel && required.End > required.Start)
                session?.Transfers.Fail(request, required, CloudFileStatus.InvalidRequest);
        }
    }

    public void Report(CloudRequest request, long total, long completed) =>
        CfReportProviderProgress(request.Connection, request.Transfer, total, completed);

    public unsafe void Execute(CloudRequest request, CloudRange range, CloudFileStatus status, ReadOnlySpan<byte> data)
    {
        var operation = new Operation
        {
            Size = (uint)sizeof(Operation),
            Type = 0, // CF_OPERATION_TYPE_TRANSFER_DATA
            Connection = request.Connection,
            Transfer = request.Transfer,
            Request = request.Request
        };
        fixed (byte* buffer = data)
        {
            var parameters = new TransferData
            {
                Size = (uint)sizeof(TransferData),
                Offset = range.Start,
                Length = range.End - range.Start,
                Status = status,
                Buffer = buffer
            };
            Check(CfExecute(operation, ref parameters), "交付云盘文件内容");
        }
    }
}
