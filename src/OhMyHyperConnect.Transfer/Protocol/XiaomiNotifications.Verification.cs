using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiNotificationProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiNotifications
{
    // 关闭再开启通知时，剪贴板等功能可能仍持有同一条认证连接。只跨订阅保留防混淆信息。
    internal sealed class ConnectionHistory
    {
        private readonly HashSet<string> _previous = new(StringComparer.Ordinal);
        private bool _checkAll;

        internal long UnansweredQueries { get; set; }
        internal bool RequiresQuery(string app) => _checkAll || _previous.Contains(app);

        internal void Remember(IEnumerable<string> apps)
        {
            if (_checkAll) return;
            foreach (var app in apps)
            {
                if (!_previous.Add(app) || _previous.Count <= NotificationApps.MaximumCount * 4) continue;
                // 长连接上反复换选也要限制内存。丢弃记录后对后续包统一要求核对。
                _previous.Clear();
                _checkAll = true;
                return;
            }
        }
    }

    internal ConnectionHistory History { get; init; } = new();
    private HashSet<string>? _queryScope;
    private long _queryStarted;
    private long? _queryDeadline;
    private bool _isolatedQuery;
    private bool _recoveringQuery;
    private bool _refreshPending;
    private NotificationVerification _verification;

    private bool CanSettleQuery(long arrived) => History.UnansweredQueries > 0 &&
        (History.UnansweredQueries > 1 || arrived >= _queryStarted);

    // 查询和订阅各有时限。收到正文、切换选择和手动刷新都不能重置当前批次的重试间隔。
    private async ValueTask<Packet> ReadNextAsync(ChannelReader<Packet> incoming, Func<bool> canReceiveForwards,
        CancellationToken token, CancellationToken sessionToken)
    {
        while (_queryDeadline is { } due)
        {
            token.ThrowIfCancellationRequested();
            var remaining = due - Environment.TickCount64;
            if (remaining > 0)
            {
                if (incoming.TryRead(out var queued)) return queued;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                try { return await incoming.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested) { }
            }
            _queryDeadline = null;
            if (_refreshPending)
            {
                // 旧查询超时仍占一个回执位置。补发使用会话取消信号，避免被订阅重试打断。
                await StartQueryAsync(sessionToken);
                continue;
            }
            if (_key != null && (_verification == NotificationVerification.Checking || _awaitingQuery.Count > 0 ||
                _accepted.Count > 0 && _verification != NotificationVerification.SubscriptionTimedOut))
            {
                _verification = _isolatedQuery ? NotificationVerification.TimedOut : NotificationVerification.Inconclusive;
                Report();
            }
            if (_key != null) CheckRemaining(canReceiveForwards());
        }
        return await incoming.ReadAsync(token);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (_verification is NotificationVerification.Revoked or NotificationVerification.Checking ||
            _waitingForPermission) return;
        if (_passiveOnly || _key == null || !_deviceAuthorized)
        {
            _verification = NotificationVerification.Unavailable;
            Report();
            return;
        }
        _verification = NotificationVerification.Checking;
        Report();
        // 自动核对可能早于用户点击。合并连续刷新，等本轮答复或超时再发一次新查询。
        if (_queryDeadline != null) _refreshPending = true;
        else await StartQueryAsync(token);
    }

    private async Task StartQueryAsync(CancellationToken token, bool recovering = false)
    {
        token.ThrowIfCancellationRequested();
        _refreshPending = false;
        var scope = new HashSet<string>(_accepted, StringComparer.Ordinal);
        scope.UnionWith(_awaitingQuery);
        _isolatedQuery = History.UnansweredQueries == 0;
        _recoveringQuery = recovering;
        if (!_isolatedQuery)
        {
            // query_callback 没有请求号，无法假定新旧回执按发送顺序到达。重叠期间只允许
            // 撤销所有在途查询都覆盖的应用。跨订阅时这个交集为空。
            if (_queryScope == null) scope.Clear();
            else scope.IntersectWith(_queryScope);
        }
        var request = Query();
        var limit = RetryInterval * Attempts;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        _queryScope = scope;
        _queryDeadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        History.UnansweredQueries++;
        MediaTrace.Log.Packet($"Notifications -> query scope={scope.Count} isolated={_isolatedQuery}");
        _queryStarted = Stopwatch.GetTimestamp();
        try { await publish(request, timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // 发送中断时无法确定对端是否已收包。保留回执位置，按同一时限处理。
            _queryDeadline = Environment.TickCount64;
        }
    }

    private async Task HandleQueryAsync(JsonElement data, int? code, long arrived, bool canReceiveForwards,
        CancellationToken token)
    {
        if (!CanSettleQuery(arrived)) return;
        var scope = _queryScope;
        var list = Field(data, "result");
        if (code is not (1 or 0 or -3) || code == 1 && list.ValueKind != JsonValueKind.Array) return;
        var active = new HashSet<string>(StringComparer.Ordinal);
        if (code == 1)
        {
            foreach (var item in list.EnumerateArray())
            {
                // 不完整或自相重复的清单既不能确认重选，也不能按空清单撤销全部应用。
                if (Text(item, "packageName") is not { } app || !NotificationApps.IsPackageName(app)) return;
                if (scope?.Contains(app) == true && !active.Add(app)) return;
            }
        }

        History.UnansweredQueries--;
        if (scope == null) return;
        var current = _isolatedQuery && Environment.TickCount64 < _queryDeadline;
        MediaTrace.Log.Packet($"Notifications <- query scope={scope.Count} active={active.Count} current={current}");
        if (code == 1)
        {
            // 先撤销再确认，核心层才能逐步收窄和扩充同一选择版本的快照。
            if (_accepted.RemoveWhere(app => scope.Contains(app) && !active.Contains(app)) > 0) Report();
            if (current)
            {
                _accepted.UnionWith(_awaitingQuery.Where(active.Contains));
                _awaitingQuery.ExceptWith(scope);
            }
        }
        if (History.UnansweredQueries > 0)
        {
            CheckRemaining(canReceiveForwards, "手机已取消所选应用的订阅，请重新开启。");
            return;
        }

        _queryScope = null;
        _queryDeadline = null;
        if (scope.Count > 0 && current && code == -3)
        {
            CheckFailure(code);
            return;
        }
        if (_key == null) return;
        if (_refreshPending)
        {
            // 已按原查询的范围收窄授权。只有点击后发出的独立查询才能完成手动核对。
            await StartQueryAsync(token);
            return;
        }
        // 迟到的回执和查询期间新增的包都不能完成核对。所有旧回执到齐后最多补一次独立
        // 查询，避免手机每次都延迟答复时循环发送。
        var checking = _verification == NotificationVerification.Checking;
        var needsQuery = _awaitingQuery.Count > 0 || !scope.IsSupersetOf(_accepted) ||
            checking && !current && _accepted.Count > 0;
        if (current && code == 0 && scope.Count > 0)
            _verification = NotificationVerification.Unavailable;
        else if (needsQuery && (current || !_recoveringQuery))
        {
            if (!current) _verification = NotificationVerification.Checking;
            Report();
            await StartQueryAsync(token, recovering: !current);
        }
        else if (needsQuery)
            _verification = NotificationVerification.TimedOut;
        else if (checking)
            _verification = current && code == 1 ? NotificationVerification.Checked : NotificationVerification.Unavailable;
        Report();
        CheckRemaining(canReceiveForwards, code == 0 ? "手机未能核对通知订阅，请刷新重试。" :
            "手机已取消所选应用的订阅，请重新开启。");
    }
}
