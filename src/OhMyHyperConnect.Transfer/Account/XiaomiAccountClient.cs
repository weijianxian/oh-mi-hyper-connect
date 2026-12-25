// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client/XiaomiLyraIdentity.cs).
// 二维码仅传给显示回调，同一次授权用于注册两套设备密钥。
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

internal sealed class XiaomiCredentials(string userId, string cUserId, byte[] security, string serviceToken) : IDisposable
{
    public string UserId { get; } = userId;
    public string CUserId { get; } = cUserId;
    public byte[] Security { get; } = security;
    public string ServiceToken { get; } = serviceToken;

    public void Dispose() => CryptographicOperations.ZeroMemory(Security);
}

internal sealed class XiaomiAccountClient(Func<CookieContainer?, HttpMessageHandler> createHandler) : IDisposable
{
    private const string LoginUrl = "https://account.xiaomi.com/pass/serviceLogin?sid=miconnect&_json=true";
    private const string QrUrl = "https://account.xiaomi.com/longPolling/loginUrl";
    private const string IdmOrigin = "https://idm.api.io.mi.com";
    private const string CertificatePath = "/appgateway/miot/miconnect_server/MiconnectService/common/";
    private readonly HttpClient _certificates = new(createHandler(null)) { Timeout = TimeSpan.FromSeconds(30) };

    internal static HttpMessageHandler CreateHandler(CookieContainer? cookies) => new HttpClientHandler
    {
        UseCookies = cookies is not null,
        CookieContainer = cookies ?? new CookieContainer(),
        AllowAutoRedirect = cookies is not null,
        AutomaticDecompression = DecompressionMethods.All
    };

    internal async Task<XiaomiCredentials> LoginAsync(
        Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var client = new HttpClient(createHandler(cookies)) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OhMyHyperConnect/1.0 (Windows)");
        var initial = await GetJsonAsync(client, new Uri(LoginUrl), cancellationToken).ConfigureAwait(false);
        if (Required(initial, "sid") != "miconnect")
            throw new InvalidDataException("小米账号返回了错误的登录服务。");

        using var query = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["sid"] = "miconnect",
            ["qs"] = Required(initial, "qs"),
            ["callback"] = Required(initial, "callback"),
            ["serviceParam"] = Required(initial, "serviceParam"),
            ["_sign"] = Required(initial, "_sign"),
            ["_qrsize"] = "400",
            ["_locale"] = "zh_CN",
            ["_hasLogo"] = "false"
        });
        var qrUri = new Uri(QrUrl + "?" + await query.ReadAsStringAsync(cancellationToken));
        var qr = await GetJsonAsync(client, qrUri, cancellationToken).ConfigureAwait(false);
        if (!Succeeded(qr))
            throw new InvalidDataException("获取小米登录二维码失败，请重试。");

        var expires = qr.TryGetProperty("timeout", out var timeout) && timeout.TryGetInt32(out var seconds)
            ? Math.Clamp(seconds, 30, 600) : 30;
        var image = await client.GetByteArrayAsync(Endpoint(qr, "qr"), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await showQrCode(image).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var authorized = await PollAsync(client, Endpoint(qr, "lp"), expires, cancellationToken).ConfigureAwait(false);
        if (authorized.TryGetProperty("code", out _) && !Succeeded(authorized))
            throw new InvalidDataException("小米账号未授权登录，请重新扫码。");

        var location = Endpoint(authorized, "location");
        using var callback = await client.GetAsync(location, cancellationToken).ConfigureAwait(false);
        callback.EnsureSuccessStatusCode();
        var final = callback.RequestMessage?.RequestUri ?? location;
        var token = ServiceToken(cookies, location, final);
        var userId = authorized.GetProperty("userId");
        var uid = userId.ValueKind == JsonValueKind.Number ? userId.GetRawText() : Required(authorized, "userId");
        var cUserId = authorized.TryGetProperty("cUserId", out var value) ? value.GetString() ?? "" : "";
        var security = Convert.FromBase64String(Required(authorized, "ssecurity"));
        if (security.Length == 0)
            throw new InvalidDataException("小米账号未返回有效的登录凭据。");
        return new XiaomiCredentials(uid, cUserId, security, token);
    }

    private static async Task<JsonElement> PollAsync(
        HttpClient client, Uri url, int expires, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(expires));
        while (true)
        {
            using var poll = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            poll.CancelAfter(TimeSpan.FromSeconds(50));
            try
            {
                return await GetJsonAsync(client, url, poll.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (poll.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                if (deadline.IsCancellationRequested)
                    throw new TimeoutException("小米登录二维码已过期，请重新获取。");
                // 单次长轮询超时后，在同一个二维码的有效期内继续等待。
            }
        }
    }

    internal static async Task<JsonElement> GetJsonAsync(
        HttpClient client, Uri url, CancellationToken cancellationToken)
    {
        var bytes = await client.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
        var offset = bytes.AsSpan().StartsWith("&&&START&&&"u8) ? "&&&START&&&"u8.Length : 0;
        using var document = JsonDocument.Parse(bytes.AsMemory(offset));
        return document.RootElement.Clone();
    }

    private static string ServiceToken(CookieContainer cookies, Uri location, Uri final)
    {
        var endpoints = new[] { location, final, new Uri(IdmOrigin) };
        foreach (var name in new[] { "miconnect_serviceToken", "serviceToken" })
        {
            foreach (var uri in endpoints)
            {
                if (cookies.GetCookies(uri)[name]?.Value is { Length: > 0 } token)
                    return token;
            }
        }
        throw new InvalidDataException("未取得小米互联登录凭据，请重新扫码。");
    }

    internal Task<string> GetIssuerAsync(XiaomiCredentials credentials, CancellationToken cancellationToken) =>
        RequestCertificateAsync(credentials, CertificatePath + "lv2Cert", "{}"u8.ToArray(), cancellationToken);

    internal async Task<XiaomiDeviceIdentity> RegisterAsync(
        XiaomiCredentials credentials, bool receive, CancellationToken cancellationToken)
    {
        var deviceId = (receive ? "windows-receiver-" : "windows-") + Guid.NewGuid().ToString("N");
        var deviceType = XiaomiLyraAccount.DeviceTypeFor(receive);
        var did = XiaomiLyraAccount.DeviceHash(deviceId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var commonName = XiaomiLyraAccount.DeviceSubject(credentials.UserId, did, deviceType);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + commonName),
            key, HashAlgorithmName.SHA256);
        var csr = request.CreateSigningRequestPem();
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { did, deviceType, csr }) + "\n");
        var certificate = await RequestCertificateAsync(
            credentials, CertificatePath + "lyra/getCert", payload, cancellationToken).ConfigureAwait(false);
        return new XiaomiDeviceIdentity(deviceId, key.ExportPkcs8PrivateKey(), certificate);
    }

    private async Task<string> RequestCertificateAsync(
        XiaomiCredentials credentials, string path, byte[] payload, CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60));
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(credentials.Security);
        digest.AppendData(nonce);
        var key = digest.GetHashAndReset();
        try
        {
            var data = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, payload));
            var hash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(8));
            var input = $"POST&{path}&data={data}&rc4_hash__={hash}&{Convert.ToBase64String(key)}";
            var signature = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
            using var request = new HttpRequestMessage(HttpMethod.Post, IdmOrigin + "/app" + path)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["_nonce"] = Convert.ToBase64String(nonce),
                    ["data"] = data,
                    ["rc4_hash__"] = hash,
                    ["signature"] = signature
                })
            };
            request.Headers.UserAgent.ParseAdd("IDM");
            request.Headers.Add("X-XIAOMI-PROTOCAL-FLAG", "PROTOCAL-HTTPS");
            request.Headers.Add("MIOT-ENCRYPT-ALGORITHM", "ENCRYPT-AES");
            request.Headers.Add("SHA-ALGORITHM", "HASH-SHA256");
            request.Headers.Add("Cookie", $"serviceToken={credentials.ServiceToken}; cUserId={credentials.CUserId}");

            using var response = await _certificates.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var clear = bytes.Length > 0 && bytes[0] == (byte)'{'
                ? bytes : XiaomiLyraCrypto.Decrypt(key, Convert.FromBase64String(Encoding.ASCII.GetString(bytes)));
            using var document = JsonDocument.Parse(clear);
            if (!Succeeded(document.RootElement))
                throw new InvalidDataException("小米互联拒绝了设备证书申请。");
            return Required(document.RootElement.GetProperty("result"), "cert");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static Uri Endpoint(JsonElement element, string property) =>
        Uri.TryCreate(Required(element, property), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri : throw new InvalidDataException("小米账号返回的登录地址无效。");

    private static string Required(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text
            ? text : throw new InvalidDataException("小米账号返回的信息不完整，请重新登录。");

    private static bool Succeeded(JsonElement result) =>
        result.TryGetProperty("code", out var code) && code.TryGetInt32(out var number) && number == 0;

    public void Dispose() => _certificates.Dispose();
}
