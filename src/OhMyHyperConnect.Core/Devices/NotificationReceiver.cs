using System.Threading.Channels;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>用户选择、手机确认和本机展示在同一处核对。通知正文只交给当前会话的收件器。</summary>
internal sealed class NotificationReceiver(IReadOnlyList<string> initial, CancellationToken stopped)
{
    private readonly Lock _gate = new();
    private readonly Channel<IReadOnlyList<string>> _selections = Channel.CreateBounded<IReadOnlyList<string>>(16);
    private readonly Channel<NotificationSubscription> _updates = Channel.CreateBounded<NotificationSubscription>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Dictionary<string, string?> _deliveries = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _requested = initial;
    private NotificationSubscription? _current;
    private int _version;
    private int _reportedVersion;
    private bool _closed;

    internal ChannelReader<IReadOnlyList<string>> Selections => _selections.Reader;
    internal ChannelReader<NotificationSubscription> Updates => _updates.Reader;

    internal bool PermissionRevoked
    {
        get { lock (_gate) return _current?.Verification == NotificationVerification.Revoked; }
    }

    internal bool TryRefresh()
    {
        lock (_gate)
        {
            if (_closed || stopped.IsCancellationRequested || _current is not { CanRefresh: true }) return false;
            // 连续刷新可合并。队列已满时保留现有订阅及选择版本。
            if (_selections.Reader.Count == 1 && _selections.Reader.TryPeek(out var next) && next is NotificationRefresh)
                return true;
            return _selections.Writer.TryWrite(new NotificationRefresh(_requested));
        }
    }

    internal bool TrySelect(IReadOnlyList<string> packages)
    {
        lock (_gate)
        {
            if (_closed || stopped.IsCancellationRequested) return false;
            if (_requested.SequenceEqual(packages)) return true;
            // 不能跳过中间一次取消勾选。积压时由调用方按最新选择重新建立订阅。
            if (!_selections.Writer.TryWrite(packages))
            {
                _closed = true;
                return false;
            }
            _requested = packages;
            _version++;
            if (_current == null) return true;
            var retained = _current.Packages.Where(packages.Contains).ToArray();
            var phase = retained.Length > 0 ? NotificationPhase.Confirmed :
                _current.AwaitingMiLinkPermission || _current.Phase == NotificationPhase.AwaitingPermission
                    ? NotificationPhase.AwaitingPermission : NotificationPhase.AwaitingForward;
            Update(Array.AsReadOnly(retained), phase, _current.NotInstalled,
                _current.Verification == NotificationVerification.Revoked
                    ? NotificationVerification.Revoked : NotificationVerification.None, _current.AwaitingMiLinkPermission);
            return true;
        }
    }

    internal void Confirm(NotificationSubscription state)
    {
        lock (_gate)
        {
            if (_closed || stopped.IsCancellationRequested || state == null ||
                state.SelectionVersion < 0 || state.SelectionVersion > _version) return;
            var accepted = state.Packages is { Count: 0 } ? Array.Empty<string>() : NotificationApps.CopyValid(state.Packages);
            if (accepted == null) return;
            if (state.Phase != NotificationPhase.Confirmed && (accepted.Count != 0 ||
                state.Phase is not (NotificationPhase.AwaitingPermission or NotificationPhase.AwaitingForward))) return;
            if (state.SelectionVersion != _version)
            {
                // 设备撤权可能先于排队中的换选。旧快照只能保留本机仍允许的独立转发项。
                if (state.Verification != NotificationVerification.Revoked) return;
                var retained = _current?.Packages.Where(accepted.Contains).ToArray() ?? [];
                Update(Array.AsReadOnly(retained), retained.Length > 0
                    ? NotificationPhase.Confirmed : NotificationPhase.AwaitingForward,
                    _current?.NotInstalled ?? [], NotificationVerification.Revoked, false);
                return;
            }
            if (_current?.Verification == NotificationVerification.Revoked &&
                state.Verification != NotificationVerification.Revoked) return;
            if (!accepted.All(_requested.Contains)) return;
            // 连续保存时可能跳过中间版本的新增和撤销。新版本的首个完整快照取代本地交集。
            // 同版本后续回执只能单向增加或撤销，防止互相冲突的确认替换授权。
            if (_reportedVersion == _version && _current != null && !_current.Packages.All(accepted.Contains) &&
                !accepted.All(_current.Packages.Contains)) return;

            _reportedVersion = _version;
            _closed = state.Phase == NotificationPhase.Confirmed && accepted.Count == 0;
            Update(accepted, state.Phase, state.NotInstalled, state.Verification, state.AwaitingMiLinkPermission);
        }
    }

    private void Update(IReadOnlyList<string> accepted, NotificationPhase phase, IReadOnlyList<string> notInstalled,
        NotificationVerification verification, bool awaitingMiLinkPermission, bool deliveryChanged = false)
    {
        // 安装状态仅供展示，只保留本次选择中尚未获准的包。异常提示不能影响有效授权和撤销。
        IReadOnlyList<string> missing = notInstalled is { Count: > 0 and <= NotificationApps.MaximumCount }
            ? Array.AsReadOnly(_requested.Where(app => !accepted.Contains(app) && notInstalled.Contains(app)).ToArray())
            : [];
        foreach (var removed in _deliveries.Keys.Except(accepted).ToArray()) _deliveries.Remove(removed);
        if (_deliveries.ContainsValue(null)) phase = NotificationPhase.Receiving;
        if (!deliveryChanged && _current?.SelectionVersion == _version && _current.Phase == phase &&
            _current.Verification == verification && _current.AwaitingMiLinkPermission == awaitingMiLinkPermission &&
            _current.Packages.SequenceEqual(accepted) && _current.NotInstalled.SequenceEqual(missing)) return;
        _current = new NotificationSubscription(accepted, phase)
        {
            SelectionVersion = _version,
            Verification = verification,
            AwaitingMiLinkPermission = awaitingMiLinkPermission,
            NotInstalled = missing,
            Deliveries = new Dictionary<string, string?>(_deliveries, StringComparer.Ordinal).AsReadOnly()
        };
        _updates.Writer.TryWrite(_current);
    }

    internal void Receive(PhoneNotification notification, IPhoneNotificationSink sink)
    {
        lock (_gate)
        {
            if (_closed || stopped.IsCancellationRequested || notification is not { CanDisplay: true } ||
                _current?.Packages.Contains(notification.PackageName, StringComparer.Ordinal) != true) return;
            string? error = null;
            try { sink.Show(notification); }
            catch (NotificationDisplayException failure) { error = failure.Message; }
            if (_deliveries.TryGetValue(notification.PackageName, out var last) && last == error) return;
            _deliveries[notification.PackageName] = error;
            Update(_current.Packages, NotificationPhase.Confirmed, _current.NotInstalled,
                _current.Verification, _current.AwaitingMiLinkPermission, deliveryChanged: true);
        }
    }

    internal bool IsCurrent(NotificationSubscription update)
    {
        lock (_gate) return ReferenceEquals(_current, update);
    }

    internal IReadOnlyList<string>? NewSelectionAfter(int? failedVersion)
    {
        lock (_gate)
            return _current?.Verification != NotificationVerification.Revoked &&
                failedVersion >= 0 && failedVersion < _version ? _requested : null;
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _selections.Writer.TryComplete();
            _updates.Writer.TryComplete();
        }
    }
}
