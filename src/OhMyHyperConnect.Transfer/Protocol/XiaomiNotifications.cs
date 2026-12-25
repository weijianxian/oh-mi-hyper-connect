using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiNotificationProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>一台已认证设备的一次通知订阅。收包和握手串行，关闭时归还订阅与本次协商的密钥。</summary>
internal sealed partial class XiaomiNotifications(
    string peerFullId, string localFullId, IReadOnlyList<string> packages,
    Func<byte[], CancellationToken, Task> publish, Action<NotificationSubscription> subscribed,
    Action<PhoneNotification> received)
{
    internal sealed record Packet(byte[] Data, string? AssistantId = null, bool IsCast = false,
        IReadOnlyList<string>? Selection = null, bool Refresh = false)
    {
        // 同一帧或同一收件箱里已排队的回执，不能用来确认消费它们时才发起的核对。
        internal long Arrived { get; init; } = Stopwatch.GetTimestamp();
        internal bool IsRpc { get; init; }

        internal void WriteTo(ChannelWriter<Packet> writer)
        {
            if (writer.TryWrite(this)) return;
            CryptographicOperations.ZeroMemory(Data);
            writer.TryComplete();
        }
    }

    private const int Attempts = 5;
    private const int PermissionAttempts = 20;
    private const string NoAppsConfirmed = "手机未确认所选应用，请检查应用是否已安装并允许通知。";
    private const string QueryTimeout = "手机未响应通知订阅核对，请重新连接手机并重新开启通知同步。";
    private string[] _selection = packages.ToArray();
    private int _selectionVersion;
    private long _selectionChangedAt;

    // 发过 sub 的包都要负责退订，包括尚未收到回执的包。同一时间只等待一批 sub。
    private readonly HashSet<string> _submitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _subscriptionStarted = new(StringComparer.Ordinal);
    private List<string>? _pending;
    private readonly HashSet<string> _batchOverlap = new(StringComparer.Ordinal);

    // 同名包重选或重新协商后，旧 sub 回执和新回执无法区分。逐项成功后还要用后续查询核对。
    private readonly HashSet<string> _awaitingQuery = new(StringComparer.Ordinal);
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forwarded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notInstalled = new(StringComparer.Ordinal);
    private readonly XiaomiNotificationIdentityMap _identities = new();
    private readonly Queue<(long At, string Tag, string? Fingerprint, string Content, string Source)> _recent = new();
    private NotificationSubscription? _lastReport;
    private AesGcm? _key;
    private int _keyNumber;
    private int _resets;
    private bool _deviceAuthorized;
    private bool _waitingForPermission;
    private bool _assistantPermissionHint;
    private bool _passiveOnly;
    private bool _receivingMiLink;

    internal TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(3);
    internal Action<bool>? MiLinkReceivingChanged { get; init; }
    // 仅核对进度或等待授权状态变化时，单独报告给宿主，避免重复触发订阅确认。
    internal Action<NotificationSubscription>? VerificationChanged { get; init; }

    private bool AllForwarded => _forwarded.Count == _selection.Length;
    private bool NeedsExchange => !_passiveOnly && _key == null && !AllForwarded;
    private bool NeedsSubscription(string app) => !_forwarded.Contains(app) && !_submitted.Contains(app);
    private bool CanStartBatch => _key != null && _submitted.Count < _selection.Length &&
        (_pending == null || !_waitingForPermission && _pending.All(_forwarded.Contains)) &&
        _selection.Any(NeedsSubscription);
    private bool HasMiLinkWork => _accepted.Count > 0 || _pending != null || CanStartBatch ||
        (_awaitingQuery.Count > 0 && _queryDeadline != null);

    internal async Task RunAsync(ChannelReader<Packet> incoming, Func<string?> assistantId, CancellationToken token,
        Func<bool>? castReady = null)
    {
        if (!NotificationApps.IsValid(_selection)) throw new ArgumentException("请选择有效应用。", nameof(packages));
        Func<bool> canReceiveForwards = () => assistantId() != null || castReady?.Invoke() == true || _forwarded.Count > 0;
        int attempts = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (CanStartBatch) _pending = _selection.Where(NeedsSubscription).ToList();
                var batch = _pending;
                var key = _key;
                bool requesting = NeedsExchange || batch != null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (requesting)
                {
                    if (key == null) await publish(Exchange(), token);
                    else if (batch != null) await SendBatchAsync(batch, attempts, token);
                    attempts++;
                    deadline.CancelAfter(RetryInterval);
                }
                try
                {
                    do
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var packet = await ReadNextAsync(incoming, canReceiveForwards, deadline.Token, token);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            if (packet.Refresh)
                                await RefreshAsync(token);
                            else if (packet.Selection is { } selection)
                            {
                                await ChangeSelectionAsync(selection, packet.Arrived, token);
                                if (_key != null) CheckRemaining(canReceiveForwards());
                            }
                            else if (packet.AssistantId == null || packet.AssistantId == assistantId())
                                await HandleAsync(packet, canReceiveForwards(), token);
                        }
                        catch (JsonException) { /* 丢弃单个不完整的通知包，继续读取同一连接。 */ }
                        finally { CryptographicOperations.ZeroMemory(packet.Data); }
                    }
                    // 无关通知和连续勾选不延长当前批次的确认时限。
                    while (key == _key && batch == _pending && !CanStartBatch && (requesting || !NeedsExchange));
                    attempts = 0;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    if (!PrepareRetry(attempts, canReceiveForwards())) attempts = 0;
                }
            }
        }
        catch (ChannelClosedException)
        {
            throw new NotificationUnavailableException("手机通知过多，请减少所选应用后重新开启。");
        }
        finally
        {
            _identities.Clear();
            _recent.Clear();
            if (_receivingMiLink) MiLinkReceivingChanged?.Invoke(false);
            _key?.Dispose();
            _key = null;
            if (_submitted.Count > 0)
            {
                History.Remember(_submitted);
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await publish(Subscription(_submitted.ToArray(), false), shutdown.Token); }
                catch (Exception) { /* 已断开的设备会在新连接上重新订阅。 */ }
            }
        }
    }

    private async Task SendBatchAsync(IReadOnlyList<string> batch, int attempts, CancellationToken token)
    {
        // 已提交项留在原批次等待回执及退订。独立转发只免去对应包的再次申请。
        var requested = batch.Where(app => !_forwarded.Contains(app)).ToArray();
        if (requested.Length == 0) return;
        // 手机没有逐批请求号。范围缩小时先等原回执，仅在原等待窗口的最后一次补发剩余项。
        // 明确返回等待授权的手机仍按正常授权节奏核对最新选择。
        if (requested.Length < batch.Count && !_waitingForPermission && attempts < Attempts - 1) return;
        if (attempts > 0 && !_deviceAuthorized) await publish(Acknowledge(_keyNumber), token);
        token.ThrowIfCancellationRequested();
        if (attempts == 0 || !_submitted.IsSupersetOf(requested))
        {
            _batchOverlap.Clear();
            _batchOverlap.UnionWith(batch.Where(app => _submitted.Contains(app) || History.RequiresQuery(app)));
        }
        var request = Subscription(requested, true);
        MediaTrace.Log.Packet($"Notifications -> subscribe apps={requested.Length} attempt={attempts + 1}");
        _submitted.UnionWith(requested);
        // 扩批只给新申请的包建立时间界限，普通重试仍可接收首次发送后的回执。
        var started = Stopwatch.GetTimestamp();
        await publish(request, token);
        foreach (var app in requested) _subscriptionStarted.TryAdd(app, started);
        if (_notInstalled.RemoveWhere(requested.Contains) > 0) Report();
    }

    private bool PrepareRetry(int attempts, bool canReceiveForwards)
    {
        if (_passiveOnly || _key == null && AllForwarded) return false;
        if (_pending is { } pending)
        {
            // 整批已有独立转发时只等已发请求的回执。到期后允许下一批继续使用当前连接。
            if (pending.Count > 0 && pending.All(_forwarded.Contains))
            {
                if (attempts < Attempts) return true;
                _pending = null;
                FinishPermissionWait();
                return false;
            }
            // 首次授权被挂起时整批均未获准，下一次按最新选择申请。普通重试只补发原批次的保留项。
            if (_waitingForPermission && !_deviceAuthorized)
            {
                // 已结算的包随本次重试重新加入，单独收到它的回执仍可能来自上一批。
                foreach (var app in _submitted.Except(pending))
                {
                    _batchOverlap.Add(app);
                    _subscriptionStarted.Remove(app);
                }
                _pending = _selection.Where(app => !_forwarded.Contains(app) || pending.Contains(app)).ToList();
            }
            if (_pending.Count == 0)
            {
                _pending = null;
                FinishPermissionWait();
                return false;
            }
        }
        if (attempts < (_waitingForPermission ? PermissionAttempts : Attempts)) return true;

        _pending = null;
        if (_deviceAuthorized && (_accepted.Count > 0 || canReceiveForwards) &&
            _verification != NotificationVerification.Checking)
        {
            _verification = NotificationVerification.SubscriptionTimedOut;
            Report();
        }
        CheckRemaining(canReceiveForwards, _waitingForPermission
            ? "手机尚未授权通知同步，请在手机上允许后重新开启。"
            : "手机未响应通知订阅，请检查互联互通和系统版本。",
            globalFailure: _key == null || !_deviceAuthorized);
        return false;
    }

    private NotificationUnavailableException SelectionFailure(string message) =>
        new(message) { FailedSelectionVersion = _selectionVersion };

    private void CheckRemaining(bool canReceiveForwards, string failure = NoAppsConfirmed, bool globalFailure = false)
    {
        if (HasMiLinkWork || AllForwarded) return;
        if (!canReceiveForwards)
        {
            if (globalFailure) throw new NotificationUnavailableException(failure);
            if (_selection.All(_notInstalled.Contains))
                throw SelectionFailure("手机未安装所选应用，请更改选择。");
            throw SelectionFailure(_awaitingQuery.Count > 0 && _verification != NotificationVerification.Unavailable
                ? QueryTimeout : failure);
        }
        // 单个包未安装或不在查询结果中时，保留会话供后续换选。设备级失败才停用 MiLink。
        if (globalFailure || _key == null) WaitForForward();
    }

    private async Task ChangeSelectionAsync(IReadOnlyList<string> selection, long arrived, CancellationToken token)
    {
        var next = selection.ToArray();
        if (!NotificationApps.IsValid(next)) throw new ArgumentException("请选择有效应用。", nameof(selection));
        if (_selection.SequenceEqual(next)) return;

        var removed = _submitted.Except(next).ToArray();
        _selection = next;
        _selectionChangedAt = arrived;
        _selectionVersion++;
        _refreshPending = false;
        _accepted.IntersectWith(next);
        _awaitingQuery.IntersectWith(next);
        if (!_passiveOnly && _awaitingQuery.Count == 0) _verification = NotificationVerification.None;
        _forwarded.IntersectWith(next);
        _notInstalled.IntersectWith(next);
        _batchOverlap.IntersectWith(next);
        _queryScope?.IntersectWith(next);
        // 只保留当前选择仍可接收回执的包，退订范围始终以实际提交为准。
        _pending?.RemoveAll(app => !next.Contains(app));
        if (_pending?.Count == 0 && !_waitingForPermission) _pending = null;
        Report();
        if (removed.Length == 0) return;
        foreach (var app in removed) _subscriptionStarted.Remove(app);
        await publish(Subscription(removed, false), token);
        _submitted.ExceptWith(removed);
        History.Remember(removed);
    }

    private void WaitForForward()
    {
        // 小爱和投屏由手机独立授权。保留这些来源，撤销 MiLink 的全部许可。
        _passiveOnly = true;
        if (_verification != NotificationVerification.Revoked) _verification = NotificationVerification.Unavailable;
        _queryScope = null;
        _queryDeadline = null;
        ResetMiLink();
        Report();
    }

    private void ResetMiLink()
    {
        _identities.Clear();
        _key?.Dispose();
        _key = null;
        _pending = null;
        _subscriptionStarted.Clear();
        _waitingForPermission = false;
        _refreshPending = false;
        _queryScope?.Clear();
        _awaitingQuery.Clear();
        _accepted.Clear();
    }

    private async Task HandleAsync(Packet packet, bool canReceiveForwards, CancellationToken token)
    {
        // 换选不会重建收件箱。跨包读取期间取消勾选再选回，旧正文仍须丢弃，撤权回执照常处理。
        var beforeSelection = packet.Arrived < _selectionChangedAt;
        if (beforeSelection && (packet.IsCast || packet.AssistantId != null)) return;
        if (packet.IsCast)
        {
            var cast = XiaomiCastNotification.Read(packet.Data, _selection, _identities);
            MediaTrace.Log.Packet($"Notifications <- CAST accepted={cast != null}");
            if (cast != null) Deliver(cast, "cast");
            return;
        }
        using var document = JsonDocument.Parse(packet.Data, JsonOptions);
        var root = document.RootElement;
        if (packet.AssistantId is { } phone)
        {
            bool permission;
            string? messageId;
            PhoneNotification? forward;
            try
            {
                messageId = Text(root, "mid");
                forward = XiaomiAssistantProtocol.ReadForward(root, phone, peerFullId[..8],
                    XiaomiAssistantProtocol.LocalId(localFullId), _selection, out permission, _identities);
            }
            catch (InvalidOperationException) { return; }
            MediaTrace.Log.Packet($"Notifications <- assistant accepted={forward != null} permission={permission}");
            if (permission)
            {
                // 小爱提示只改变展示状态。MiLink 的扩批及授权重试由它自己的回执决定。
                _assistantPermissionHint = true;
                Report();
            }
            if (forward == null) return;
            Deliver(forward, "a2a", messageId);
            return;
        }
        var data = Field(root, "data");
        var method = Text(root, "methodName");
        var type = Text(root, "className");
        // 转为独立收件后仍处理设备撤权和主题查询的未答计数。
        if (_passiveOnly && (type, method) is not ("query_callback" or "sub_callback" or "un_sub_callback", "result"))
            return;
        var isPost = (type, method) is ("noti_post", "trans" or "handle") or ("noti_trans", "handle");
        if (isPost && !beforeSelection && _accepted.Count > 0 && _key != null)
        {
            var message = Field(data, "message");
            var number = Number(message, "messageNumber");
            var timestamp = Timestamp(message);
            var post = ReadPost(message, _key, _accepted, peerFullId, localFullId, _identities);
            MediaTrace.Log.Packet($"Notifications <- post rpc={packet.IsRpc} accepted={post != null}");
            if (post == null) return;
            var revision = number == null && timestamp == null ? null : $"{number}|{timestamp}";
            Deliver(post, "milink", revision);
            return;
        }

        byte[] reply;
        try
        {
            switch (type, method)
            {
                case ("key_callback", "success"):
                    var result = Field(data, "result");
                    if (Number(result, "encryptionNumber") is not { } number) return;
                    if (_key != null)
                    {
                        if (_keyNumber != number) return;
                        reply = Acknowledge(number);
                        break;
                    }
                    if (AllForwarded) return;
                    _key = ReadKey(result);
                    MediaTrace.Log.Packet($"Notifications <- key valid={_key != null}");
                    if (_key == null) return;
                    _keyNumber = number;
                    _pending = _selection.Where(app => !_forwarded.Contains(app)).ToList();
                    FinishPermissionWait();
                    reply = Acknowledge(number);
                    break;

                case ("key_callback", "error") when _key == null:
                    MediaTrace.Log.Packet($"Notifications <- key error={Number(data, "code")}");
                    CheckFailure(Number(data, "code"));
                    return;

                case ("sub_callback", "result"):
                    if (Number(data, "code") is not { } status) return;
                    MediaTrace.Log.Packet($"Notifications <- subscribe code={status}");
                    // 新增包已移除或超时，迟到的设备级撤权仍然有效。
                    bool revoked = status == -1 || _deviceAuthorized && status == -2;
                    if (status != 1)
                    {
                        // 整批失败没有包名可供区分，发出当前批次前到达的失败不能结束本批。
                        if (!revoked && (_pending == null && _awaitingQuery.Count == 0 ||
                            _subscriptionStarted.Count == 0 || _subscriptionStarted.Values.Any(at => at > packet.Arrived)))
                            return;
                        CheckFailure(status);
                        return;
                    }
                    if (_pending == null && _awaitingQuery.Count == 0 && _accepted.Count == 0) return;
                    var added = ApplySubscription(data, packet.Arrived);
                    if (added && _queryDeadline == null) await StartQueryAsync(token);
                    CheckRemaining(canReceiveForwards);
                    return;

                // 手机即使已关闭设备开关或撤销授权，仍可能同时返回逐项退订成功。
                case ("un_sub_callback", "result") when _key != null || _deviceAuthorized || _passiveOnly:
                case ("query_callback", "result"):
                    var code = Number(data, "code");
                    MediaTrace.Log.Packet($"Notifications <- {type} code={code} rpc={packet.IsRpc}");
                    // 首次逐项确认前的退订也可能收到手机关闭总开关的回执。
                    if (type == "un_sub_callback" && !_deviceAuthorized && code != -1) return;
                    if (code is -1 or -2)
                    {
                        if (type == "query_callback" && !packet.IsRpc && CanSettleQuery(packet.Arrived))
                            History.UnansweredQueries--;
                        _verification = NotificationVerification.Revoked;
                        throw new NotificationUnavailableException("手机通知权限已失效，请确认授权后重新开启。");
                    }
                    if (type == "un_sub_callback")
                    {
                        if (code == -3 && _key != null) CheckFailure(code);
                        return;
                    }
                    if (!packet.IsRpc) await HandleQueryAsync(data, code, packet.Arrived, canReceiveForwards, token);
                    return;

                default:
                    return;
            }
        }
        catch (NotificationUnavailableException) when (canReceiveForwards || _verification == NotificationVerification.Revoked)
        {
            // 即使随后直接退出，也要在退订和清理前把设备撤权同步交给收件器。
            WaitForForward();
            if (!canReceiveForwards) throw;
            return;
        }
        await publish(reply, token);
    }

    private bool ApplySubscription(JsonElement data, long arrived)
    {
        var eligible = _selection.Where(app =>
            _subscriptionStarted.TryGetValue(app, out var started) && started <= arrived).ToArray();
        var successes = Accepted(data, eligible, out var rejected, out var notInstalled);
        MediaTrace.Log.Packet($"Notifications <- apps eligible={eligible.Length} success={successes.Length} rejected={rejected.Length} notInstalled={notInstalled.Length}");
        // 扩批或重选后可能先收到过时的成功。即使查询先完成，后到的拒绝仍能撤销重叠项。
        _awaitingQuery.ExceptWith(rejected);
        if (_accepted.RemoveWhere(app => rejected.Contains(app) &&
            (_batchOverlap.Contains(app) || History.RequiresQuery(app))) > 0) Report();
        if (_pending == null) return false;
        var answered = _pending.Intersect(successes.Concat(rejected)).Where(_submitted.Contains).ToArray();
        if (answered.Length == 0) return false;

        // 只答复旧批次的包或已独立转发的包时，保留其余项及原重试时限。
        bool onlyOverlap = answered.All(_batchOverlap.Contains);
        if (!onlyOverlap)
            _notInstalled.UnionWith(notInstalled.Where(app => !_forwarded.Contains(app) && _submitted.Contains(app) &&
                (_pending.Contains(app) || _batchOverlap.Contains(app))));
        _pending.RemoveAll(answered.Contains);
        if (_pending.Count == 0 || !onlyOverlap) _pending = null;
        var accepted = successes.Where(answered.Contains).ToArray();
        foreach (var app in accepted)
        {
            if (History.RequiresQuery(app)) _awaitingQuery.Add(app);
            else _accepted.Add(app);
        }
        _deviceAuthorized |= accepted.Length > 0;
        if (accepted.Length > 0 && _verification != NotificationVerification.Checking)
            _verification = _awaitingQuery.Count > 0 ? NotificationVerification.Checking : NotificationVerification.None;
        if (_deviceAuthorized || _pending == null || !answered.All(_forwarded.Contains))
            _waitingForPermission = false;
        Report();
        return accepted.Length > 0;
    }

    private void FinishPermissionWait()
    {
        if (!_waitingForPermission) return;
        _waitingForPermission = false;
        Report();
    }

    private void CheckFailure(int? code)
    {
        switch (code)
        {
            case -1:
                _verification = NotificationVerification.Revoked;
                throw new NotificationUnavailableException("请在手机的「互联互通」中开启通知同步，再在电脑上重新开启。");
            case -2 when _deviceAuthorized:
                _verification = NotificationVerification.Revoked;
                throw new NotificationUnavailableException("手机通知权限已失效，请确认授权后重新开启。");
            case -2:
                _waitingForPermission = true;
                Report();
                break;
            case -3:
                History.Remember(_submitted);
                _notInstalled.Clear();
                _verification = NotificationVerification.None;
                ResetMiLink();
                Report();
                if (++_resets >= Attempts)
                    throw new NotificationUnavailableException("通知会话已失效，请重新连接手机。");
                break;
            case null:
                break;
            default:
                _pending = null;
                _waitingForPermission = false;
                _awaitingQuery.Clear();
                if (!HasMiLinkWork)
                    throw new NotificationUnavailableException("手机拒绝了通知订阅，请检查通知授权后重试。");
                Report();
                break;
        }
    }

    private void Report()
    {
        // 同一个应用可能同时经过 CAST 和 MiLink 到达，界面确认数相同也必须同步通道权限。
        var receiving = _accepted.Count != 0 && _key != null && !_passiveOnly;
        if (receiving != _receivingMiLink)
        {
            _receivingMiLink = receiving;
            MiLinkReceivingChanged?.Invoke(receiving);
        }
        var apps = _selection.Where(app => _accepted.Contains(app) || _forwarded.Contains(app)).ToArray();
        _identities.Retain(apps);
        var missing = _selection.Where(app => _notInstalled.Contains(app) && !apps.Contains(app)).ToArray();
        var phase = apps.Length > 0 ? NotificationPhase.Confirmed :
            _waitingForPermission || _assistantPermissionHint
                ? NotificationPhase.AwaitingPermission : NotificationPhase.AwaitingForward;
        if (_lastReport?.SelectionVersion == _selectionVersion && _lastReport.Phase == phase &&
            _lastReport.Packages.SequenceEqual(apps) && _lastReport.NotInstalled.SequenceEqual(missing))
        {
            var permissionChanged = _lastReport.AwaitingMiLinkPermission != _waitingForPermission;
            if (_lastReport.Verification == _verification && !permissionChanged) return;
            _lastReport = _lastReport with
            {
                Verification = _verification,
                AwaitingMiLinkPermission = _waitingForPermission
            };
            // 未单独监听进度时，收件器仍须获知设备撤权和未转发应用的授权等待状态。
            if (VerificationChanged != null) VerificationChanged(_lastReport);
            else if (_verification == NotificationVerification.Revoked || permissionChanged && !AllForwarded)
                subscribed(_lastReport);
            return;
        }
        _lastReport = new NotificationSubscription(Array.AsReadOnly(apps), phase)
        {
            SelectionVersion = _selectionVersion,
            Verification = _verification,
            AwaitingMiLinkPermission = _waitingForPermission,
            NotInstalled = Array.AsReadOnly(missing)
        };
        subscribed(_lastReport);
    }

    private void Deliver(PhoneNotification notification, string source, string? revision = null)
    {
        // 小爱的 mid 在整个会话中标识一条消息。无版本的 CAST 只和同一通知的最新内容比较，
        // 否则 A → B → A 会把最后一次更新误判为第一条的重发。
        static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        var content = Digest($"{notification.Title.Length}:{notification.Title}{notification.Content}");
        string? fingerprint = null;
        if (!string.IsNullOrWhiteSpace(revision))
            fingerprint = source == "a2a" ? Digest($"a2a\0{revision}") :
                Digest($"{source}\0{notification.Tag}\0{content}\0{revision}");
        long now = Environment.TickCount64;
        while (_recent.TryPeek(out var entry) && now - entry.At >= 60_000) _recent.Dequeue();
        if (fingerprint != null && _recent.Any(item => item.Fingerprint == fingerprint)) return;
        var previous = _recent.LastOrDefault(item => item.Tag == notification.Tag);
        var sameContent = previous.Content == content;
        if (fingerprint == null && sameContent && previous.Source == source) return;
        if (source == "a2a") _assistantPermissionHint = false;
        if (source != "milink" && _forwarded.Add(notification.PackageName))
        {
            _notInstalled.Remove(notification.PackageName);
            if (_pending?.Contains(notification.PackageName) == true) _batchOverlap.Add(notification.PackageName);
            if (AllForwarded) _waitingForPermission = false;
            Report();
        }
        var duplicate = sameContent && previous.Source != source && now - previous.At < 2000;
        if (_recent.Count == 128) _recent.Dequeue();
        _recent.Enqueue((now, notification.Tag, fingerprint, content, source));
        if (!duplicate) received(notification);
    }
}
