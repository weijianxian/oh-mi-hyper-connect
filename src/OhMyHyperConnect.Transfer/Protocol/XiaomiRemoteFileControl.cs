using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// DistributedFile 使用 SDK 的 FromBytes 包携带 JSON-RPC，回调与请求应答共用一个读取者。
internal sealed class XiaomiRemoteFileControl(IXiaomiMediaChannel channel, string localId, string peerShortId,
    string peerFullId, IProgress<RemoteFileAccess> progress)
{
    internal const string Service = "com.milink.service:DistributedFile";
    internal const string IndexService = "com.milink.service:DistributedFileServer";
    private const string Listener = "serverstatuslistener@1";
    private const int MaxMessage = 64 * 1024;
    private const int PathRequest = 1;
    private const int InitRequest = 2;
    private readonly Lock _queryGate = new();
    private int _requestId = InitRequest;
    private CancellationTokenSource? _category;

    internal async Task<XiaomiRemoteFileGrant> AuthorizeAsync(CancellationToken token)
    {
        await RequestAsync(PathRequest, "distributedfile.getPathInfo", [localId], token);
        var callback = new { packageName = "com.milink.service", name = "DistributedFile", handleName = Listener };
        await RequestAsync(InitRequest, "distributedfile.init", [localId, callback], token);
        while (true)
        {
            if (await ReceiveAsync(null, token) is { } grant) return grant;
        }
    }

    internal async Task WatchAsync(CancellationTokenSource access, CancellationToken token)
    {
        try
        {
            while (true) await ReceiveAsync(access, token);
        }
        finally { await access.CancelAsync(); }
    }

    internal async Task<RemoteFileListing> QueryCategoryAsync(int type, string request, XiaomiRemoteFileIndex index,
        CancellationToken token)
    {
        using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
        int id;
        lock (_queryGate)
        {
            id = checked(++_requestId);
            _category = query;
        }
        try
        {
            await RequestAsync(id, "distributedfile.queryTypeDb", [localId, type, request], query.Token);
            var result = await index.ReadAsync(request, query.Token);
            query.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new RemoteFileException("手机未提供此分类，可按文件夹浏览。");
        }
        finally
        {
            lock (_queryGate) _category = null;
        }
    }

    private Task RequestAsync(int id, string method, object[] parameters, CancellationToken token)
    {
        var message = new { jsonrpc = "2.0", id, method, @params = parameters };
        return channel.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), token);
    }

    private async Task<XiaomiRemoteFileGrant?> ReceiveAsync(CancellationTokenSource? access, CancellationToken token)
    {
        byte[] bytes = await channel.ReceiveAsync(token);
        try
        {
            if (bytes.Length is 0 or > MaxMessage) throw new InvalidDataException();
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object || message.GetProperty("jsonrpc").GetString() != "2.0")
                throw new InvalidDataException();
            message.TryGetProperty("id", out var id);
            if (!message.TryGetProperty("method", out var name))
            {
                // getPathInfo 和 init 的普通 result 都不能作为授权凭据。
                if (!id.TryGetInt32(out int request) || request < PathRequest || request > Volatile.Read(ref _requestId))
                    throw new InvalidDataException();
                if (message.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                {
                    if (request <= InitRequest)
                        throw new RemoteFileException("手机拒绝了文件服务请求，请检查互联互通权限。");
                    // 分类的单次错误只结束对应清单。旧回执不能取消新请求，撤权仍由授权回调处理。
                    lock (_queryGate)
                    {
                        if (request == _requestId) _category?.Cancel();
                    }
                }
                return null;
            }

            string method = name.GetString() ?? throw new InvalidDataException();
            if (!method.StartsWith(Listener + ".", StringComparison.Ordinal)) throw new InvalidDataException();
            var parameters = message.GetProperty("params");
            if (parameters.ValueKind != JsonValueKind.Array || parameters.GetArrayLength() < 1 ||
                !(string.Equals(parameters[0].GetString(), peerShortId, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(parameters[0].GetString(), peerFullId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();

            XiaomiRemoteFileGrant? grant = null;
            RemoteFileException? denied = null;
            try
            {
                if (method == Listener + ".onInitResult")
                {
                    if (access != null || parameters.GetArrayLength() < 3 || parameters[1].GetInt32() != 0)
                        throw new RemoteFileException("手机未授权文件访问，请检查手机上的互联互通权限。");
                    grant = XiaomiRemoteFileGrant.Read(parameters[2]);
                }
                else if (method == Listener + ".onNotifyEvent")
                {
                    HandleEvent(parameters[1].GetString(), access != null);
                }
            }
            catch (RemoteFileException ex)
            {
                // 已撤权时立即取消下载，回执使用仍在工作的控制通道。
                if (access != null) await access.CancelAsync();
                denied = ex;
            }

            if (id.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) || id.GetRawText().Length > 128)
                    throw new InvalidDataException();
                var ack = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result = (object?)null });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                await channel.SendAsync(ack, timeout.Token, waitForAck: false);
            }
            if (denied != null) throw denied;
            return grant;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void HandleEvent(string? value, bool connected)
    {
        switch (value)
        {
            case "authing":
            case "authBind":
            case "authPcBind":
            case "authPcPin":
                if (connected) throw new RemoteFileException("手机需要重新授权，请重新连接。");
                progress.Report(value == "authing" ? RemoteFileAccess.WaitingForPhone : RemoteFileAccess.ConfirmTrust);
                break;
            case "authGuide":
                throw new RemoteFileException("请在手机设置中开启小米互联互通并允许文件访问。");
            case "authReject":
            case "userReject":
                throw new RemoteFileException("手机已拒绝文件访问。");
            case "authFail":
            case "authFailPin":
                throw new RemoteFileException("手机未通过信任验证，请重新连接。");
            case "serverDead":
                throw new RemoteFileException("手机已关闭文件服务。");
        }
    }
}

// 凭据只传给本次连接。避免使用会将密码写入 ToString 的记录类型。
internal sealed class XiaomiRemoteFileGrant
{
    internal required string UserName { get; init; }
    internal required string Password { get; init; }
    internal required IReadOnlyList<string> Roots { get; init; }
    internal required ushort Port { get; init; }

    internal static XiaomiRemoteFileGrant Read(JsonElement value)
    {
        using var nested = value.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(value.GetString()!, new JsonDocumentOptions { MaxDepth = 4 }) : null;
        var data = nested?.RootElement ?? value;
        if (data.ValueKind != JsonValueKind.Object)
            throw new RemoteFileException("手机未提供可用的文件共享。");

        JsonElement Field(string current, string legacy) =>
            data.TryGetProperty(current, out var field) || data.TryGetProperty(legacy, out field) ? field : default;
        string? Text(string current, string legacy)
        {
            var field = Field(current, legacy);
            return field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : field.GetString();
        }

        string? user = Text("mUserName", "userName");
        string? password = Text("mPassword", "password");
        var port = Field("mPort", "port");
        ushort number = port.ValueKind == JsonValueKind.Undefined ? (ushort)0 : port.GetUInt16();
        string? primary = Text("mSambaRoot", "sambaRoot")?.Trim().Trim('/');
        var list = Field("mSambaRootList", "sambaRootList");
        // 旧 SambaUserInfo 省略共享名时的协议默认值。显式空目录或拒绝后不得换共享重试。
        if (Field("mSambaRoot", "sambaRoot").ValueKind == JsonValueKind.Undefined &&
            list.ValueKind == JsonValueKind.Undefined) primary = "sdcard";

        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(primary)) AddRoot(primary);
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name)
                    AddRoot(name.Trim().Trim('/'));
            }
        }

        if (string.IsNullOrWhiteSpace(user) || user.Length > 256 || user.Any(char.IsControl) ||
            string.IsNullOrEmpty(password) || password.Length > 1024 || password.Contains('\0') ||
            roots.Count == 0 || !string.IsNullOrEmpty(primary) && roots[0] != primary)
            throw new RemoteFileException("手机未提供有效的共享目录或访问凭据。");

        return new XiaomiRemoteFileGrant
        {
            UserName = user, Password = password, Roots = roots.AsReadOnly(), Port = number == 0 ? (ushort)445 : number
        };

        void AddRoot(string name)
        {
            // 仅采纳本次授权明确列出的单段共享名，不把路径、管理共享或服务器地址当作根。
            if (RemoteFilePath.ValidRoot(name) && seen.Add(name)) roots.Add(name);
        }
    }
}
