using System.Collections.ObjectModel;

namespace OhMyHyperConnect.Core.Devices;

public enum NotificationPhase { AwaitingPermission, AwaitingForward, Confirmed, Receiving }

/// <summary>本次连接上 MiLink 的核对进度，独立于正文到达和本机展示结果。</summary>
public enum NotificationVerification
{
    None,
    Checking,
    Checked,
    TimedOut,
    Inconclusive,
    SubscriptionTimedOut,
    Revoked,
    Unavailable
}

/// <summary>通过应用选择队列请求核对当前清单，沿用原选择版本。</summary>
public sealed class NotificationRefresh : ReadOnlyCollection<string>
{
    internal NotificationRefresh(IReadOnlyList<string> packages) : base(packages.ToArray()) { }
}

/// <summary>当前有效的全部应用。手机可以逐步确认应用，也可以撤销先前的确认。</summary>
public sealed record NotificationSubscription(
    IReadOnlyList<string> Packages, NotificationPhase Phase = NotificationPhase.Confirmed)
{
    /// <summary>当前会话内应用选择的本地版本，从零开始。防止已移除的应用重新选中后沿用旧确认。</summary>
    public int SelectionVersion { get; init; }

    public NotificationVerification Verification { get; init; }

    /// <summary>MiLink 正等待手机授权，其他来源可能已经转发了部分应用的通知。</summary>
    public bool AwaitingMiLinkPermission { get; init; }

    // 独立转发也可能提示授权，不能因此阻止已经超时的订阅核对。
    public bool CanRefresh => !AwaitingMiLinkPermission &&
        Verification is not (NotificationVerification.Checking or NotificationVerification.Revoked) &&
        (Phase != NotificationPhase.AwaitingPermission ||
         Verification is NotificationVerification.TimedOut or NotificationVerification.Inconclusive);

    /// <summary>手机在本次选择中明确答复未安装的应用。</summary>
    public IReadOnlyList<string> NotInstalled { get; init; } = [];

    /// <summary>收到正文的应用及最近一次提交结果。成功值为 null，失败值为本机错误提示。</summary>
    public IReadOnlyDictionary<string, string?> Deliveries { get; init; } = ReadOnlyDictionary<string, string?>.Empty;
}

/// <summary>只在当前已认证设备会话内展示。Tag 用于在电脑上替换同一条通知。</summary>
public sealed class PhoneNotification(string packageName, string tag, string title, string content)
{
    public string PackageName { get; } = packageName;
    public string Tag { get; } = tag;
    public string Title { get; } = title;
    public string Content { get; } = content;

    internal bool CanDisplay => !string.IsNullOrWhiteSpace(Tag) && Title is not null && Content is not null &&
        (!string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Content));
}

/// <summary>每次订阅独占一组本机通知，结束时只清理这一组。</summary>
public interface IPhoneNotificationSink : IAsyncDisposable
{
    void Show(PhoneNotification notification);
}

public sealed class NotificationUnavailableException(string message) : Exception(message)
{
    /// <summary>仅当前应用选择失败时提供其版本。设备撤权、服务关闭和连接失败影响所有选择。</summary>
    public int? FailedSelectionVersion { get; init; }
}

/// <summary>单条通知已到达，但未能交给系统。其他消息仍可继续接收。</summary>
public sealed class NotificationDisplayException(string message) : Exception(message);

public static class NotificationApps
{
    // 即使全部是自定义包名，订阅请求也要能装入一条 MessageCenter 动态主题。
    public const int MaximumCount = 64;
    public const int MaximumLength = 128;

    public static bool IsValid(IReadOnlyList<string> packages) =>
        packages is { Count: > 0 and <= MaximumCount } && packages.All(IsPackageName) &&
        packages.Distinct(StringComparer.Ordinal).Count() == packages.Count;

    internal static IReadOnlyList<string>? CopyValid(IReadOnlyList<string> packages)
    {
        if (packages is not { Count: > 0 and <= MaximumCount }) return null;
        var copy = packages.ToArray();
        return IsValid(copy) ? Array.AsReadOnly(copy) : null;
    }

    public static bool IsPackageName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaximumLength || !name.Contains('.')) return false;
        var start = true;
        foreach (var c in name)
        {
            if (start && !char.IsAsciiLetter(c)) return false;
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.')) return false;
            start = c == '.';
        }
        return !start;
    }
}
