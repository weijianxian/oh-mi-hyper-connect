using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Web;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string Service = "i.mi.com";

    private static Uri Callback(string? value)
    {
        var uri = Https(value);
        if (uri.IdnHost is not (Service or "cn.i.mi.com") ||
            uri.AbsolutePath is not ("/sts" or "/sts/"))
            throw new InvalidDataException("授权回调地址与小米云盘不符。");
        return uri;
    }

    private async Task<Uri> LoginUriAsync(CancellationToken token)
    {
        const string entry = "/api/user/login?followUp=https%3A%2F%2Fi.mi.com%2F&_locale=zh_CN";
        var data = await CloudDataAsync(entry, null, token).ConfigureAwait(false);
        var uri = Https(Required(data, "loginUrl"));
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (uri.IdnHost != AccountHost || uri.AbsolutePath != AccountLogin.AbsolutePath ||
            query["sid"] != Service || query["_json"] is not null)
            throw new InvalidDataException("小米云盘登录服务与预期不符。");
        if (query.GetValues("callback") is not [var callback])
            throw InvalidResponse();
        _ = Callback(callback);
        return Https(uri.AbsoluteUri + "&_json=true");
    }

    private async Task<XiaomiDriveSession> ScanAsync(
        Func<ReadOnlyMemory<byte>, Task> display, CancellationToken token)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(TimeSpan.FromSeconds(45));
        var login = await LoginUriAsync(setup.Token).ConfigureAwait(false);
        using var initial = await SendAsync(login, setup.Token).ConfigureAwait(false);
        var parameters = await ReadJsonAsync(initial, setup.Token).ConfigureAwait(false);
        if (Required(parameters, "code") is not ("70016" or "0") || Required(parameters, "sid") != Service)
            throw new InvalidDataException("小米账号未提供云盘扫码授权入口。");
        var callback = Required(parameters, "callback");
        _ = Callback(callback);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["sid"] = Service,
            ["callback"] = callback,
            ["qs"] = Required(parameters, "qs"),
            ["_sign"] = Required(parameters, "_sign"),
            ["serviceParam"] = Required(parameters, "serviceParam"),
            ["_locale"] = "zh_CN",
            ["_group"] = "DEFAULT",
            ["_qrsize"] = "360",
            ["_hasLogo"] = "false",
            ["showActiveX"] = "false",
            ["needTheme"] = "false",
            ["theme"] = "",
            ["bizDeviceType"] = "",
            ["_dc"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["deviceFingerprint"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))
        });
        var query = await form.ReadAsStringAsync(setup.Token).ConfigureAwait(false);
        var device = $"deviceId=wb_{Guid.NewGuid():D}; pass_ua=web; uLocale=zh_CN";
        var qrUri = Https("https://account.xiaomi.com/longPolling/loginUrl?" + query);
        using var response = await SendAsync(qrUri, setup.Token, device).ConfigureAwait(false);
        var qr = await ReadJsonAsync(response, setup.Token).ConfigureAwait(false);
        if (Required(qr, "code") != "0")
            throw new InvalidDataException("无法获取小米云盘二维码，请重试。");
        var image = Https(Required(qr, "qr"));
        var poll = Https(Required(qr, "lp"));
        var ticket = HttpUtility.ParseQueryString(image.Query)["ticket"];
        if (!InDomain(image, AccountHost) || image.AbsolutePath != "/pass/qr/login" ||
            !InDomain(poll, AccountHost) || poll.AbsolutePath != "/lp/s" ||
            string.IsNullOrEmpty(ticket) || ticket != HttpUtility.ParseQueryString(poll.Query)["k"])
            throw new InvalidDataException("小米云盘扫码地址或票据不匹配。");
        if (Field(qr, "loginUrl") is { } loginUrl)
        {
            var target = Https(loginUrl);
            var targetQuery = HttpUtility.ParseQueryString(target.Query);
            if (!InDomain(target, AccountHost) || target.AbsolutePath != "/longPolling/login" ||
                targetQuery["sid"] != Service || targetQuery["ticket"] != ticket)
                throw new InvalidDataException("二维码与本次小米云盘授权不匹配。");
        }

        if (!int.TryParse(Required(qr, "timeout"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var seconds) || seconds <= 0)
            throw InvalidResponse();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(seconds, 300)));
        try
        {
            using var picture = await SendAsync(image, setup.Token).ConfigureAwait(false);
            RequireOk(picture);
            var bytes = await ReadLimitedAsync(picture.Content, 1024 * 1024, setup.Token).ConfigureAwait(false);
            if (bytes.Length < 33 || !bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 2048 ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 2048)
                throw new InvalidDataException("小米云盘二维码图片无效。");
            deadline.Token.ThrowIfCancellationRequested();
            await display(bytes).WaitAsync(deadline.Token).ConfigureAwait(false);
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                using var result = await SendAsync(poll, deadline.Token, device).ConfigureAwait(false);
                if (result.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.RequestTimeout or
                    HttpStatusCode.GatewayTimeout)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
                    continue;
                }
                deadline.Token.ThrowIfCancellationRequested();
                using var finish = CancellationTokenSource.CreateLinkedTokenSource(token);
                finish.CancelAfter(TimeSpan.FromSeconds(45));
                return await CompleteAsync(result, poll, null, finish.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("小米云盘二维码已过期，请重新扫码。");
        }
    }

    private async Task<XiaomiDriveSession> ExchangeAsync(XiaomiDriveSession saved, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var uri = await LoginUriAsync(timeout.Token).ConfigureAwait(false);
        // 长期凭据只发送到已核验服务、回调、主机和路径的账号入口。
        var cookie = $"userId={saved.UserId}; passToken={saved.PassToken}";
        using var result = await SendAsync(uri, timeout.Token, cookie).ConfigureAwait(false);
        if ((int)result.StatusCode is >= 300 and < 400)
            throw new CloudLoginRequiredException();
        return await CompleteAsync(result, uri, saved, timeout.Token).ConfigureAwait(false);
    }

    private async Task<XiaomiDriveSession> CompleteAsync(
        HttpResponseMessage response, Uri issuer, XiaomiDriveSession? saved, CancellationToken token)
    {
        var grant = await ReadJsonAsync(response, token).ConfigureAwait(false);
        var code = Required(grant, "code");
        if (code == "70031")
            throw new TimeoutException("小米云盘二维码已过期，请重新扫码。");
        if (code != "0" || Field(grant, "securityStatus") != "0" ||
            Field(grant, "notificationUrl") is { Length: > 0 } ||
            Field(grant, "captchaUrl") is { Length: > 0 } and not "null" ||
            Field(grant, "sid") is { } sid && sid != Service)
            throw new CloudLoginRequiredException();

        var userId = Required(grant, "userId");
        var account = ResponseCookies(response, issuer).GetCookies(AccountLogin);
        if (saved is not null && saved.UserId != userId ||
            account["userId"] is { } user && user.Value != userId)
            throw new CloudLoginRequiredException();

        var pass = Field(grant, "passToken") ?? saved?.PassToken;
        DateTimeOffset? passExpires = saved?.PassExpires;
        if (response.Headers.TryGetValues("Set-Cookie", out var headers) &&
            headers.Any(h => h.TrimStart().StartsWith("passToken=", StringComparison.OrdinalIgnoreCase)))
        {
            // 服务端指定的域、路径、持久化和过期限制优先于响应体中的值。
            var cookie = account["passToken"];
            pass = cookie is { Secure: true, Discard: false, Expired: false } && cookie.Expires != DateTime.MinValue
                ? cookie.Value : null;
            passExpires = pass is null ? null : cookie!.Expires.ToUniversalTime();
        }

        var callback = Callback(Required(grant, "location"));
        using var exchange = await SendAsync(callback, token).ConfigureAwait(false);
        if (exchange.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther)
        {
            if (!Uri.TryCreate(callback, exchange.Headers.Location, out var target) ||
                Https(target.AbsoluteUri).IdnHost is not (Service or "cn.i.mi.com"))
                throw new InvalidDataException("小米云盘授权跳转地址无效。");
        }
        else
        {
            RequireOk(exchange);
        }
        var cloud = ResponseCookies(exchange, callback).GetCookies(Cloud);
        if (cloud["userId"]?.Value != userId || cloud["serviceToken"] is not { Expired: false } service)
            throw new CloudLoginRequiredException();
        DateTimeOffset? expires = service.Expires == DateTime.MinValue ? null : service.Expires.ToUniversalTime();
        return new XiaomiDriveSession(userId, service.Value, expires, pass, passExpires);
    }
}
