// usersCard 接口与字段参考 Aurum807/mi-hyperconnect-lite 0c8a730 的 identity/qr.rs。
// 资料请求独立于登录，头像只在当前会话的内存中使用。
using System.Text.Json;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

internal static class XiaomiProfileClient
{
    private const string CardUrl = "https://api.account.xiaomi.com/pass/usersCard?ids=";
    private static readonly string[] ImageDomains = ["mi-img.com", "xiaomi.com", "mi.com", "xiaomi.net"];

    internal static async Task<AccountProfile?> FetchAsync(
        HttpMessageHandler handler, string userId, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OhMyHyperConnect/1.0 (Windows)");
        var url = new Uri(CardUrl + Uri.EscapeDataString(userId));
        var root = await XiaomiAccountClient.GetJsonAsync(client, url, cancellationToken).ConfigureAwait(false);
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() != 1)
            return null;

        var card = list[0];
        if (card.ValueKind != JsonValueKind.Object ||
            (card.TryGetProperty("userId", out var id) && id.ToString() != userId))
            return null;

        var nickname = Text(card, "miliaoNick") ?? Text(card, "aliasNick") ?? string.Empty;
        var icon = Text(card, "miliaoIcon") ?? Text(card, "miliaoIcon_orig");
        var avatar = await GetAvatarAsync(client, icon, cancellationToken).ConfigureAwait(false);
        return new AccountProfile(nickname, avatar);
    }

    private static string? Text(JsonElement card, string name)
    {
        if (!card.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) || text.Any(char.IsControl) ? null : text;
    }

    private static async Task<ReadOnlyMemory<byte>> GetAvatarAsync(
        HttpClient client, string? icon, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(icon, UriKind.Absolute, out var url))
            return default;
        try
        {
            // 无 Cookie 的客户端关闭了自动重定向，逐跳确认小米图片域名。
            for (int hop = 0; hop <= 3; hop++)
            {
                if (!url.IsDefaultPort || url.UserInfo.Length != 0 ||
                    !ImageDomains.Any(domain => url.IdnHost == domain ||
                        url.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)))
                    return default;
                if (url.Scheme == Uri.UriSchemeHttp)
                    url = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
                if (url.Scheme != Uri.UriSchemeHttps)
                    return default;

                using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } next)
                    return default;
                url = new Uri(url, next);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UriFormatException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // 头像不可用时仍展示已经取得的昵称。
        }
        return default;
    }
}
