using System.Globalization;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>只接收本次请求期间手机发来的前台应用和网页。没有接力消息时返回空。</summary>
public interface IAppRelayTransport
{
    Task<AppRelayPreview?> GetAppRelayAsync(TransferDevice device, CancellationToken cancellationToken);
}

// 避免自动生成包含完整网址和页面内容的记录字符串。
public sealed class AppRelayPreview(string packageName, string name, string description, string? address = null)
{
    public string PackageName { get; } = packageName;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public Uri? WebAddress { get; } = ValidateAddress(address);
    private readonly bool _hasAddress = address != null;
    public bool AddressRejected => _hasAddress && WebAddress == null;

    private static Uri? ValidateAddress(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 } ||
            !(value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
              value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) return null;
        foreach (char c in value)
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format) return null;

        var authority = value.AsSpan(value.IndexOf(':') + 3);
        int end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        if (authority.IsEmpty || authority[^1] == ':' || authority.ContainsAny('@', '%') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.UserInfo.Length != 0 || uri.Port == 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;

        // 预览和启动使用同一个 URI。国际化域名以 ASCII 形式完整显示。
        try
        {
            var canonical = new UriBuilder(uri) { Host = uri.IdnHost }.Uri;
            return canonical.IdnHost == uri.IdnHost && canonical.Port == uri.Port &&
                canonical.Scheme == uri.Scheme && canonical.UserInfo.Length == 0 ? canonical : null;
        }
        catch (UriFormatException) { return null; }
    }
}
