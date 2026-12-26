using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OhMyHyperConnect.Shell;

internal sealed record ReleaseCheckResult(string Message, Uri? ReleasePage = null);

internal static class ReleaseChecker
{
    private const string Repository = "weijianxian/oh-mi-hyper-connect";
    private const string LatestRelease = $"https://api.github.com/repos/{Repository}/releases/latest";
    private const string NoRelease = "暂未找到公开的稳定版。";
    private const int MaxTagLength = 1 + 3 * 10 + 2; // v、三个 Int32 和两个点
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    internal static async Task<ReleaseCheckResult> CheckAsync(CancellationToken token)
    {
        if (typeof(App).Assembly.GetName().Version is not { Build: >= 0 } version)
            return new("无法读取当前应用版本。");

        // 与“关于”使用相同的三段版本号，忽略构建号。
        var current = new Version(version.Major, version.Minor, version.Build);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
        request.Headers.UserAgent.ParseAdd($"OhMyHyperConnect/{current}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");

        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return new(NoRelease);
            case HttpStatusCode.Forbidden:
            case HttpStatusCode.TooManyRequests:
                return new("GitHub 暂时限制了访问，请稍后重试。");
            case HttpStatusCode.RequestTimeout:
            case HttpStatusCode.GatewayTimeout:
                return new("检查更新超时，请重试。");
            case HttpStatusCode.OK:
                break;
            default:
                return new($"无法获取 GitHub 发布信息（HTTP {(int)response.StatusCode}），请稍后重试。");
        }

        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream,
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, token).ConfigureAwait(false);
        var release = document.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            return new(NoRelease);

        // 只接受打包脚本约定的标签，发布页固定指向本项目。
        var tag = release.GetProperty("tag_name").GetString() ?? throw new JsonException();
        if (tag.Length > MaxTagLength || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Version.TryParse(tag.AsSpan(1), out var latest))
            return new(NoRelease);

        if (latest <= current) return new($"暂无更新，最新稳定版为 {tag}。");
        return new($"发现新版本 {tag}。", new Uri($"https://github.com/{Repository}/releases/tag/{tag}"));
    }
}
