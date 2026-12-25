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

    private async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken token, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        if (InDomain(uri, AccountHost) && cookie is not null)
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            request.Headers.Add("Origin", "https://account.xiaomi.com");
            request.Headers.Referrer = new Uri("https://account.xiaomi.com/");
        }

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

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int limit, CancellationToken token)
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
            throw new InvalidDataException("无法读取小米云盘响应。");
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        RequireOk(response);
        var bytes = await ReadLimitedAsync(response.Content, 4 * 1024 * 1024, token).ConfigureAwait(false);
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
        var json = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
        var result = Field(json, "R");
        var code = Field(json, "code");
        if (result == "401" || code is "401" or "70016" or "3")
            throw new CloudLoginRequiredException();
        if (result == "403" || code == "403")
        {
            if (isItem) throw new CloudItemAccessException();
            throw new CloudLoginRequiredException();
        }
        if (code != "0")
            throw new InvalidDataException("小米云盘未能完成请求，请稍后重试。");

        var data = Property(json, "data", JsonValueKind.Object);
        if (session is not null)
        {
            var user = ResponseCookies(response, uri).GetCookies(uri)["userId"]?.Value;
            if (user is not null && user != session.UserId ||
                Field(json, "userId") is { } owner && owner != session.UserId ||
                Field(data, "userId") is { } id && id != session.UserId)
                throw new InvalidDataException("小米云盘返回的账号与当前授权不符。");
        }
        return data;
    }
}
