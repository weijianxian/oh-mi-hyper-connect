using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// rpcCamera 参数顺序与镜头编号核对 HyperClix 37d8b46 features/camera 和 CameraView。
// 同一命令通道串行交换。授权拒绝、超时和镜头切换都不会重放 open。
internal sealed class XiaomiCameraCommands(IXiaomiMediaChannel channel, IPAddress phone)
{
    private const long NoCamera = -20001;
    private const long ConfigureFailed = -20002;
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 16, AllowDuplicateProperties = false };
    private long _sequence;
    private int? _pendingLens;

    internal Task<XiaomiCameraStream> OpenAsync(CameraLens lens, string hardwareId,
        IProgress<CameraProgress> progress, CancellationToken token) =>
        OpenAsync(new CameraSelection(lens), hardwareId, progress, token);

    internal async Task<XiaomiCameraStream> OpenAsync(CameraSelection selection, string hardwareId,
        IProgress<CameraProgress> progress, CancellationToken token)
    {
        var (width, height) = selection.Size;
        var lens = selection.Lens;
        int id = lens switch
        {
            CameraLens.Rear => 0,
            CameraLens.Front => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(lens))
        };
        using (var query = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            query.CancelAfter(TimeSpan.FromSeconds(5));
            await CallAsync("querySupportedVersions", null, query.Token);
        }

        progress.Report(new CameraProgress(lens, CameraStage.Authorizing) { Resolution = selection.Resolution });
        token.ThrowIfCancellationRequested();
        // 请求发出后即使用户在等待授权时关窗，也要尝试撤销可能已被接受的请求。
        _pendingLens = id;
        try
        {
            await CallAsync("open", [1, id, hardwareId, 1, null,
                new { isComposing = false, isSwitchingCamera = false }], token);
        }
        catch (XiaomiCameraRpcException error) when (error.Operation == "open")
        {
            _pendingLens = null;
            throw;
        }

        progress.Report(new CameraProgress(lens, CameraStage.Starting) { Resolution = selection.Resolution });
        // configure 与 startPreview 使用同一份请求。回执中的实际输出尺寸单独用于 WFD。
        var streams = new[]
        {
            new { type = 1, width, height, origin_width = width, origin_height = height }
        };
        var stream = await CallAsync("configure", [1, id, 0, 0, streams,
            new { rotation = 0, mirrorMode = 0, disableCropRotateScale = false }], token, selection)
            ?? throw new InvalidDataException("缺少相机预览配置。");
        try
        {
            await CallAsync("startPreview", [1, id, streams], token, selection);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal async Task<XiaomiCameraStream> OpenWithRetryAsync(CameraSelection selection, string hardwareId,
        IProgress<CameraProgress> progress, Func<CancellationToken, Task> reassociateHardware,
        CancellationToken token)
    {
        try
        {
            return await OpenAsync(selection, hardwareId, progress, token).ConfigureAwait(false);
        }
        catch (XiaomiCameraRpcException error) when (IsRetryable(error.Code))
        {
            token.ThrowIfCancellationRequested();
            await CloseAsync().ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await reassociateHardware(deadline.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                return await OpenAsync(selection, hardwareId, progress, token).ConfigureAwait(false);
            }
            catch (XiaomiCameraRpcException retryError)
            {
                throw new CameraUnavailableException(retryError.Message);
            }
        }
        catch (XiaomiCameraRpcException error)
        {
            throw new CameraUnavailableException(error.Message);
        }
    }

    internal async Task CloseAsync()
    {
        if (_pendingLens is not { } id) return;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await CallAsync("close", [1, id, new { isComposing = false }], cleanup.Token);
            _pendingLens = null;
        }
        catch (Exception)
        {
            // 无法确认关闭时终止整次预览，禁止继续打开另一个镜头。
            throw new CameraUnavailableException("未收到手机关闭相机的确认，请在手机上检查相机状态。");
        }
    }

    private async Task<XiaomiCameraStream?> CallAsync(string operation, object?[]? parameters,
        CancellationToken token, CameraSelection selection = default)
    {
        token.ThrowIfCancellationRequested();
        var method = "rpcCamera." + operation;
        var id = ++_sequence;
        var request = parameters == null
            ? JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method })
            : JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = parameters });
        MediaTrace.Log.Packet($"Camera -> {method} id={id} bytes={request.Length}");
        await channel.SendAsync(request, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var packet = await channel.ReceiveAsync(token);
            try
            {
                if (packet.Length is 0 or > 1024 * 1024) throw new InvalidDataException();
                using var document = JsonDocument.Parse(packet, JsonOptions);
                var reply = document.RootElement;
                if (!reply.TryGetProperty("id", out var number) || number.ValueKind != JsonValueKind.Number ||
                    !number.TryGetInt64(out var received) || received != id) continue;
                if (reply.TryGetProperty("jsonrpc", out var version) && version.GetString() != "2.0")
                    throw new InvalidDataException();

                bool error = reply.TryGetProperty("error", out var result);
                if (!error && !reply.TryGetProperty("result", out result)) throw new InvalidDataException();
                long code = ReadCode(result, "code");
                MediaTrace.Log.Packet($"Camera <- {method} id={id} error={error} code={code} bytes={packet.Length}");
                if (operation == "close" && code == NoCamera) return null; // 手机已先行关闭。
                if (error || code != 0 || result.ValueKind == JsonValueKind.False)
                    throw new XiaomiCameraRpcException(operation, code, operation switch
                    {
                        "open" or "querySupportedVersions" => "手机未允许打开相机，请检查权限和相机占用情况。",
                        "configure" or "startPreview" when selection.Resolution == CameraResolution.P1080 =>
                            "手机未接受 1080p 预览，请重新打开相机使用 720p。",
                        "configure" or "startPreview" => "手机未接受 720p 预览，请检查镜头是否支持该分辨率。",
                        _ => "手机未能关闭相机，请检查相机状态。"
                    });
                // HyperClix 只记录 mOpenFailReason 并继续 configure/startPreview。
                // 部分手机在成功回执中仍带非零诊断码，最终以 code 和后续 RPC 为准。
                return operation == "configure" ? XiaomiCameraStream.FromConfiguration(result, phone, selection) : null;
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
        }
    }

    private static long ReadCode(JsonElement result, string name) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var code)
            ? code.GetInt64() : 0;

    private static bool IsRetryable(long code) => code is NoCamera or ConfigureFailed;
}

internal sealed class XiaomiCameraRpcException(string operation, long code, string message) : Exception(message)
{
    internal string Operation { get; } = operation;
    internal long Code { get; } = code;
}
