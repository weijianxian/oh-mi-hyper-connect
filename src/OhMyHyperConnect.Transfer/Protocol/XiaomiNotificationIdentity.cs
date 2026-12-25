using System.Security.Cryptography;
using System.Text;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>同一条已校验通知提供的摘要。小爱有 ID 时，AssistantId 对应 tag|id 或无标签的 id。</summary>
internal readonly record struct XiaomiNotificationIdentity(
    string Original, string? Key, string? Number, string? AssistantId)
{
    internal bool HasTag => AssistantId != null && AssistantId != Number;
}

/// <summary>由一台已认证设备的一次订阅独占，在收件箱的单个读取循环内使用。</summary>
internal sealed class XiaomiNotificationIdentityMap(TimeProvider? clock = null)
{
    private const int Capacity = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<Observation> _entries = new(Capacity);

    private sealed class Observation(string app, XiaomiNotificationIdentity identity, long now)
    {
        internal string App { get; } = app;
        internal XiaomiNotificationIdentity Identity { get; } = identity;
        internal long LastSeen { get; set; } = now;
    }

    internal void Clear() => _entries.Clear();

    internal void Retain(IReadOnlyList<string> packages)
    {
        if (_entries.Count == 0) return;
        var selected = packages.Select(AppDigest).ToHashSet(StringComparer.Ordinal);
        _entries.RemoveAll(item => !selected.Contains(item.App));
    }

    private static string AppDigest(string package) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(package)));

    internal string Resolve(string package, XiaomiNotificationIdentity identity)
    {
        var app = AppDigest(package);
        var now = _clock.GetTimestamp();
        _entries.RemoveAll(item => _clock.GetElapsedTime(item.LastSeen, now) >= Lifetime);

        // 只刷新本条实际携带的组合。裸 ID 的重发不能延长 key 与 tag 的关联。
        var existing = _entries.Find(item => item.App == app && item.Identity == identity);
        if (existing != null) existing.LastSeen = now;
        else
        {
            if (_entries.Count == Capacity) _entries.Remove(_entries.MinBy(item => item.LastSeen)!);
            _entries.Add(new Observation(app, identity, now));
        }

        var observations = _entries.Where(item => item.App == app).Select(item => item.Identity);
        var key = identity.Key ?? FindKey(observations, identity);
        if (key == null) return identity.Original;

        // 同一个不透明 key 出现多个 ID 或多个小爱标识时，不能用它串联不同通知。
        string? number = null;
        string? assistantId = null;
        foreach (var item in observations)
        {
            if (item.Key != key) continue;
            if (!Agree(ref number, item.Number) || !Agree(ref assistantId, item.AssistantId))
                return identity.Original;
        }
        if (number == null) return identity.Original;

        // 优先沿用最早到达的相容标识。只有同帧出现的 key 和 tag|id
        // 可以连接这两种标识；裸 ID 在出现任何标签或第二个 key 后失去唯一性。
        var tagged = assistantId != null && assistantId != number;
        string? first = null;
        foreach (var item in observations)
        {
            if (item.Key == key) first ??= item.Original;
            if (item.Number != number || (tagged && item.AssistantId != assistantId)) continue;
            if ((!tagged && item.HasTag) || (item.Key != null && item.Key != key)) return identity.Original;
            first ??= item.Original;
        }
        return first ?? identity.Original;
    }

    private static string? FindKey(IEnumerable<XiaomiNotificationIdentity> observations,
        XiaomiNotificationIdentity identity)
    {
        string? key = null;
        foreach (var item in observations)
        {
            if (item.Number != identity.Number) continue;
            if (identity.HasTag && item.AssistantId != identity.AssistantId) continue;
            if ((!identity.HasTag && item.HasTag) || !Agree(ref key, item.Key)) return null;
        }
        return key;
    }

    private static bool Agree(ref string? known, string? observed)
    {
        if (observed == null) return true;
        known ??= observed;
        return known == observed;
    }
}
