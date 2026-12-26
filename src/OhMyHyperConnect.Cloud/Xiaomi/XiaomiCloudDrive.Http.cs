using System.Net;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string AccountHost = "account.xiaomi.com";
    private static readonly Uri Cloud = new("https://i.mi.com/");
    private static readonly Uri AccountLogin = new("https://account.xiaomi.com/pass/serviceLogin");

    private static Uri Https(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || address.Contains('\\') ||
            address.Any(char.IsControl))
            throw new InvalidDataException("小米云盘返回的服务地址无效。");
        return uri;
    }

    private static bool InDomain(Uri uri, string domain) =>
        uri.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        uri.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken token, string? cookie = null,
        string? meta = null)
    {
        using var request = new HttpRequestMessage(meta == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (meta != null)
        {
            if (cookie != null) throw new InvalidOperationException();
            request.Content = new FormUrlEncodedContent([new("meta", meta)]);
        }
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        if (InDomain(uri, AccountHost) && cookie is not null)
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.Add("Origin", "https://account.xiaomi.com");
            request.Headers.Referrer = new Uri("https://account.xiaomi.com/");
        }
        else if (cookie != null && uri.Host == Cloud.Host &&
            uri.AbsolutePath.StartsWith(RecorderPath + "/", StringComparison.Ordinal))
        {
            request.Headers.Referrer = new Uri(Cloud, "record");
            request.Headers.Add("Origin", Cloud.GetLeftPart(UriPartial.Authority));
            request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        }

        return await SendRequestAsync(request, token).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            // 异常中可能含有签名地址或登录参数。
            throw new HttpRequestException("无法连接小米云盘，请检查网络后重试。");
        }
    }

    private static void RequireOk(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CloudLoginRequiredException();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"小米云盘请求失败（HTTP {(int)response.StatusCode}）。",
                null, response.StatusCode);
    }

    private static CookieContainer ResponseCookies(HttpResponseMessage response, Uri issuer)
    {
        var jar = new CookieContainer { MaxCookieSize = 8192 };
        if (response.Headers.TryGetValues("Set-Cookie", out var headers))
        {
            try
            {
                foreach (var header in headers)
                    jar.SetCookies(issuer, header);
            }
            catch (CookieException)
            {
                throw new InvalidDataException("小米云盘返回的授权信息无效。");
            }
        }
        return jar;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken token,
        bool isRecording = false)
    {
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException("小米云盘响应过大。");
        try
        {
            await content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
            return await content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            if (isRecording)
            {
                // 录音接口的 JSON 有界读取，超限和格式错误按无效响应处理，断流单独上报。
                var reason = error switch
                {
                    HttpRequestException request => request.HttpRequestError,
                    HttpIOException transport => transport.HttpRequestError,
                    _ => HttpRequestError.Unknown
                };
                if (reason is not (HttpRequestError.ConfigurationLimitExceeded or HttpRequestError.InvalidResponse))
                    throw new HttpRequestException("录音数据读取中断，请重试。");
            }
            throw new InvalidDataException("无法读取小米云盘响应。");
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken token,
        bool isRecording = false)
    {
        RequireOk(response);
        var bytes = await ReadLimitedAsync(response.Content, 4 * 1024 * 1024, token, isRecording).ConfigureAwait(false);
        var offset = bytes.AsSpan().StartsWith("&&&START&&&"u8) ? "&&&START&&&"u8.Length : 0;
        try
        {
            var root = JsonElement.Parse(bytes.AsSpan(offset), new JsonDocumentOptions
            {
                MaxDepth = 32,
                AllowDuplicateProperties = false
            });
            return root.ValueKind == JsonValueKind.Object ? root : throw InvalidResponse();
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static InvalidDataException InvalidResponse() => new("小米云盘响应格式无效或缺少必要信息。");

    private static string? Field(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => throw InvalidResponse()
        };
    }

    private static string Required(JsonElement json, string name) =>
        Field(json, name) is { Length: > 0 } value ? value : throw InvalidResponse();

    private static JsonElement Property(JsonElement json, string name, JsonValueKind kind) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == kind ? value : throw InvalidResponse();

    private async Task<JsonElement> CloudDataAsync(string path, XiaomiDriveSession? session, CancellationToken token,
        bool isItem = false)
    {
        var uri = new Uri(Cloud, path);
        if (uri.Scheme != Cloud.Scheme || uri.Authority != Cloud.Authority || uri.UserInfo.Length != 0)
            throw InvalidResponse();
        var paceGalleryRequest = uri.AbsolutePath is GallerySearchPath or GalleryResultPath
            or GalleryImageListPath or GalleryTimelinePath or GalleryTrashPath
            or "/gallery/storage" or "/gallery/image/storage" or "/gallery/video/storage" ||
            uri.AbsolutePath == GalleryDateListPath && uri.Query.Contains("&startDate=", StringComparison.Ordinal);
        if (paceGalleryRequest)
            await WaitForGalleryRequestAsync(token).ConfigureAwait(false);
        string? cookie = null;
        if (session is not null)
        {
            if (session.ServiceExpires <= DateTimeOffset.UtcNow)
                throw new CloudLoginRequiredException();
            cookie = $"userId={session.UserId}; serviceToken={session.ServiceToken}";
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await SendAsync(uri, timeout.Token, cookie).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new CloudLoginRequiredException();
        if (isItem && response.StatusCode == HttpStatusCode.Forbidden)
            throw new CloudItemAccessException();
        var recording = path.StartsWith(RecorderPath + "/", StringComparison.Ordinal);
        var json = await ReadJsonAsync(response, timeout.Token, recording).ConfigureAwait(false);
        var status = Field(json, "R");
        var code = Field(json, "code");
        if (status == "401" || code is "401" or "70016" or "3")
            throw new CloudLoginRequiredException();
        if (status == "403" || code == "403")
        {
            if (isItem) throw new CloudItemAccessException();
            throw new CloudLoginRequiredException();
        }
        if (paceGalleryRequest && code == "503") throw BlockGalleryRequests();
        if (recording && code == "308")
            throw new CloudRecordingException("当前账号的录音存储在其他区域，请在小米云服务网页版查看。");
        if (recording && code == "50202")
            throw new CloudRecordingException("这条录音已不存在，请刷新录音列表。");
        // 录音允许空状态。笔记分页只有在完全省略 code 和 R 时才按 result 判断成功。
        var allowResultOnly = recording
            ? code == null && status == null
            : uri.AbsolutePath == NoteListPath &&
                !json.TryGetProperty("code", out _) && !json.TryGetProperty("R", out _);
        if (code != "0" && !(allowResultOnly && Field(json, "result") == "ok"))
        {
            if (recording && code != null) throw RecordingServiceError(uri.AbsolutePath, code);
            throw new InvalidDataException("小米云盘未能完成请求，请稍后重试。");
        }

        // 录音列表和最近删除的成功空页可省略 data，仍须核对响应头和信封中的账号。
        json.TryGetProperty("data", out var data);
        if (uri.AbsolutePath is (RecordingListPath or RecordingTrashPath) &&
            data.ValueKind is (JsonValueKind.Undefined or JsonValueKind.Null))
            data = JsonElement.Parse("{}"u8);
        if (data.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        if (session is not null) VerifyAccount(response, uri, json, data, session.UserId);
        return data;
    }

    private static void VerifyAccount(HttpResponseMessage response, Uri uri, JsonElement json, JsonElement data,
        string expected)
    {
        var user = ResponseCookies(response, uri).GetCookies(uri)["userId"]?.Value;
        if (user is not null && user != expected ||
            Field(json, "userId") is { } owner && owner != expected ||
            data.ValueKind == JsonValueKind.Object && Field(data, "userId") is { } id && id != expected)
            throw new InvalidDataException("小米云盘返回的账号与当前授权不符。");
    }
}
