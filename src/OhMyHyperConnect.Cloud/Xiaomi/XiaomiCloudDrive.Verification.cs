using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string KeybagPath = "/mic/keybag/v1/";
    private const string PushCode = "keybagCaptchaPush";
    private const string VerifyCode = "getAppkeyTokenByCaptcha";
    private const string OlderVersions = "getAppkeyByToken";
    private readonly SemaphoreSlim _verification = new(1, 1);
    private readonly Dictionary<string, DeviceGrant> _grants = [];
    private string? _pendingScope;
    private long _grantVersion;

    public event Action? VerificationChanged;

    public bool SupportsVerification(CloudService service) =>
        service is CloudService.Recordings or CloudService.Notes or CloudService.Todos or CloudService.Gallery or CloudService.Albums;

    private static string Scope(CloudService service) => service switch
    {
        CloudService.Recordings or CloudService.Notes or CloudService.Todos => "micloud",
        CloudService.Gallery or CloudService.Albums => "gallery",
        _ => throw new CloudEncryptionException()
    };

    public long GetVerificationVersion(CloudService service)
    {
        lock (_state) return CurrentGrant(service)?.Version ?? 0;
    }

    // 调用方持有 _state。查询展示状态与实际读取必须使用相同的过期规则。
    private DeviceGrant? CurrentGrant(CloudService service)
    {
        if (_session == null || _session.ServiceExpires <= DateTimeOffset.UtcNow ||
            !_grants.TryGetValue(Scope(service), out var grant)) return null;
        return grant.IsActive ? grant : null;
    }

    private void SetSession(XiaomiDriveSession? session)
    {
        bool changed;
        lock (_state)
        {
            _session = session;
            _pendingScope = null;
            changed = _grants.Count > 0;
            foreach (var grant in _grants.Values) grant.Dispose();
            _grants.Clear();
        }
        if (changed) VerificationChanged?.Invoke();
    }

    private void ExpireGrant(string scope, DeviceGrant grant)
    {
        lock (_state)
        {
            // 上一代的定时器可能已排队，不能撤销后来发布的授权。
            if (_grants.GetValueOrDefault(scope) != grant) return;
            _grants.Remove(scope);
            grant.Dispose();
        }
        VerificationChanged?.Invoke();
    }

    private void PublishGrant(XiaomiDriveSession session, string scope, DeviceGrant grant, CancellationToken token)
    {
        lock (_state)
        {
            CheckSession(session, token);
            grant.Activate(++_grantVersion, session.ServiceExpires, () => ExpireGrant(scope, grant));
            if (_grants.Remove(scope, out var old)) old.Dispose();
            _grants.Add(scope, grant);
            _pendingScope = null;
        }
    }

    public Task RequestVerificationCodeAsync(CloudService service, CancellationToken cancellationToken) =>
        RunVerificationAsync(service, VerificationOperation.SendCode, async (session, scope, trace, token) =>
        {
            lock (_state) _pendingScope = null;
            trace.Stage = VerificationStage.Challenge;
            var challenge = await ChallengeAsync(session, token).ConfigureAwait(false);
            trace.Stage = VerificationStage.ChallengeStatus;
            _ = XiaomiCloudKeyExchange.ServerZone(challenge);
            await PostVerificationAsync(session, service, PushCode, """{"hsid":2,"from":"web"}""", trace, token)
                .ConfigureAwait(false);
            trace.Stage = VerificationStage.Publish;
            lock (_state)
            {
                CheckSession(session, token);
                _pendingScope = scope;
            }
        }, cancellationToken);

    public Task VerifyDeviceAsync(CloudService service, ReadOnlyMemory<char> code, CancellationToken cancellationToken) =>
        RunVerificationAsync(service, VerificationOperation.SubmitCode, async (session, scope, trace, token) =>
        {
            if (code.Length != 6 || code.Span.ContainsAnyExceptInRange('0', '9'))
                throw new CloudVerificationException("请输入 6 位数字验证码。");
            lock (_state)
            {
                CheckSession(session, token);
                if (_pendingScope != scope)
                    throw new CloudVerificationException("请先向信任设备发送验证码。", true);
            }

            var grant = new DeviceGrant();
            try
            {
                await FetchVersionsAsync(session, service, code, grant.Keys, trace, token).ConfigureAwait(false);
                trace.Stage = VerificationStage.Publish;
                PublishGrant(session, scope, grant, token);
            }
            catch
            {
                grant.Dispose();
                throw;
            }
            VerificationChanged?.Invoke();
        }, cancellationToken);

    private Task RunVerificationAsync(CloudService service, VerificationOperation operation,
        Func<XiaomiDriveSession, string, VerificationTrace, CancellationToken, Task> run,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        if (!await _verification.WaitAsync(0, token).ConfigureAwait(false))
            throw new CloudVerificationException("正在验证设备，请稍候。");
        var trace = new VerificationTrace(service, operation);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            var session = _session ?? throw new CloudLoginRequiredException();
            if (session.ServiceExpires <= DateTimeOffset.UtcNow)
            {
                // 只读续期会清除旧验证码状态。发送新码可继续，提交旧码会要求用户重新获取。
                ValidateRoot(await ReadAsync(ChildrenPath("0", 1, 1), deadline.Token, isItem: false)
                    .ConfigureAwait(false));
                session = _session ?? throw new CloudLoginRequiredException();
            }
            try
            {
                await run(session, Scope(service), trace, deadline.Token).ConfigureAwait(false);
                trace.Report(VerificationOutcome.Success);
                return true;
            }
            catch (CloudLoginRequiredException)
            {
                // 验证接口可独立要求二次确认。只读复核账号，禁止自动重发验证码或重放票据。
                var root = await ReadAsync(ChildrenPath("0", 1, 1), deadline.Token, isItem: false).ConfigureAwait(false);
                ValidateRoot(root);
                throw new CloudVerificationException(ReferenceEquals(session, _session)
                    ? "小米云服务要求进一步验证，请在网页版确认账号安全状态。" : "登录已续期，请重新发送验证码。", true);
            }
        }
        catch (CloudVerificationException error)
        {
            trace.Report(VerificationOutcome.Rejected);
            if (error.RequiresNewCode)
            {
                lock (_state) _pendingScope = null;
            }
            throw;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException or
            CryptographicException or ArgumentException or InvalidOperationException)
        {
            trace.Report(error switch
            {
                CryptographicException => VerificationOutcome.Cryptography,
                InvalidDataException => VerificationOutcome.InvalidData,
                _ => VerificationOutcome.InvalidFormat
            });
            lock (_state) _pendingScope = null;
            throw new CloudVerificationException("无法校验小米云服务返回的设备授权，请重新获取验证码。", true);
        }
        catch (Exception error)
        {
            trace.Report(error switch
            {
                OperationCanceledException => VerificationOutcome.Canceled,
                HttpRequestException => VerificationOutcome.Network,
                _ => VerificationOutcome.Failed
            });
            throw;
        }
        finally { _verification.Release(); }
    }, cancellationToken);

    private void CheckSession(XiaomiDriveSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(session, _session))
            throw new CloudVerificationException("云服务登录状态已变化，请重新发送验证码。", true);
        if (session.ServiceExpires <= DateTimeOffset.UtcNow) throw new CloudLoginRequiredException();
    }

    private async Task<JsonElement> ChallengeAsync(XiaomiDriveSession session, CancellationToken token)
    {
        CheckSession(session, token);
        var path = FormattableString.Invariant(
            $"{KeybagPath}getEncInfo?hsid=2&appId=micloud&ts={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        return await CloudDataAsync(path, session, token).ConfigureAwait(false);
    }

    private async Task FetchVersionsAsync(XiaomiDriveSession session, CloudService service, ReadOnlyMemory<char> code,
        Dictionary<long, byte[]> keys, VerificationTrace trace, CancellationToken token)
    {
        char[]? continuation = null;
        long? before = null;
        long? total = null;
        try
        {
            // 每次取历史版本都需要新挑战和独立的临时密钥。授权尚未完整时不发布部分结果。
            while (true)
            {
                if (before != null) trace.Operation = VerificationOperation.History;
                trace.Stage = VerificationStage.Challenge;
                var challenge = await ChallengeAsync(session, token).ConfigureAwait(false);
                using var exchange = new XiaomiCloudKeyExchange(challenge, session.UserId, Scope(service), trace);
                var payload = exchange.CreateRequest(before == null ? code.Span : continuation.AsSpan(), before);
                var data = await PostVerificationAsync(session, service, before == null ? VerifyCode : OlderVersions,
                    payload, trace, token).ConfigureAwait(false);
                trace.Stage = VerificationStage.PageCount;
                if (before == null && Field(data, "totalAppKeyCnt") is { } count)
                {
                    total = Number(count);
                    if (total is < 1 or > 128) throw InvalidResponse();
                }
                var next = exchange.ReadKeys(data, keys, before, total);
                if (before == null) continuation = next;
                trace.Stage = VerificationStage.PageCount;
                if (total == null || keys.Count == total) break;
                before = keys.Keys.Min();
                if (keys.Count > total || before <= 1) throw InvalidResponse();
                if (continuation == null)
                {
                    trace.Stage = VerificationStage.Continuation;
                    throw InvalidResponse();
                }
            }
        }
        finally
        {
            if (continuation != null) Array.Clear(continuation);
        }
    }

    private async Task<JsonElement> PostVerificationAsync(XiaomiDriveSession session, CloudService service,
        string action, string payload, VerificationTrace trace, CancellationToken token)
    {
        trace.Stage = VerificationStage.SendRequest;
        CheckSession(session, token);
        if (action is not (PushCode or VerifyCode or OlderVersions)) throw InvalidResponse();
        var uri = new Uri(Cloud, KeybagPath + action);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new FormUrlEncodedContent([new("data", payload), new("serviceToken", session.ServiceToken)]);
        request.Headers.Add("Cookie", $"userId={session.UserId}; serviceToken={session.ServiceToken}");
        request.Headers.Add("Origin", Cloud.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = new Uri(Cloud, service switch
        {
            CloudService.Recordings => "record",
            CloudService.Notes or CloudService.Todos => "note/h5",
            _ => "gallery/h5"
        });
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        using var response = await SendRequestAsync(request, token).ConfigureAwait(false);
        trace.Stage = VerificationStage.Response;
        if ((int)response.StatusCode is >= 300 and < 400) throw new CloudLoginRequiredException();
        var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
        json.TryGetProperty("data", out var data);
        trace.Stage = VerificationStage.ResponseAccount;
        VerifyAccount(response, uri, json, data, session.UserId);
        trace.Stage = VerificationStage.ResponseStatus;
        if (Field(json, "R") is "401" or "403") throw new CloudLoginRequiredException();
        var code = Field(json, "code");
        if (code != "0")
            throw code switch
            {
                "401" or "403" or "70016" or "3" => new CloudLoginRequiredException(),
                "32002" => new CloudVerificationException("验证码已过期，请重新发送。", true),
                "14000000" => new CloudVerificationException("验证码有误，请核对后重新输入。"),
                "10000000" => new CloudVerificationException("验证次数已达上限，请稍后再试。", true),
                "308" => new CloudVerificationException("此区域暂不支持设备验证，请在小米云服务网页版查看。", true),
                _ => new CloudVerificationException(action == PushCode
                    ? "无法发送验证码，请确认信任设备已联网。" : "小米云服务未完成验证，请重新获取验证码。", true)
            };
        if (action == PushCode) return data;
        trace.Stage = VerificationStage.Response;
        if (data.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        trace.Stage = VerificationStage.ResponseScope;
        if (Field(data, "nameSpace") is { } scope && scope != Scope(service)) throw InvalidResponse();
        return data;
    }

    private static bool HasRecordEnvelope(JsonElement entry) =>
        entry.TryGetProperty("encryptInfo", out var info) && XiaomiCloudRecord.Supports(info);

    private XiaomiCloudRecord OpenRecord(CloudService service, JsonElement entry)
    {
        var info = Property(entry, "encryptInfo", JsonValueKind.Object);
        if (!XiaomiCloudKeyExchange.TryVersion(info, out var version)) throw InvalidResponse();
        byte[] appKey;
        lock (_state)
        {
            if (_session == null) throw new CloudLoginRequiredException();
            if (CurrentGrant(service) is not { } grant || !grant.Keys.TryGetValue(version, out var key))
                throw new CloudVerificationRequiredException();
            appKey = key.AsSpan().ToArray();
        }
        try { return new XiaomiCloudRecord(info, appKey); }
        finally { CryptographicOperations.ZeroMemory(appKey); }
    }

    // 登录变化和授权到期都清零旧密钥。使用中的记录持有独立的短期内容密钥。
    private sealed class DeviceGrant : IDisposable
    {
        private Timer? _expiry;
        private long _started;
        internal Dictionary<long, byte[]> Keys { get; } = [];
        internal long Version { get; private set; }

        internal void Activate(long version, DateTimeOffset? expires, Action expire)
        {
            var remaining = (expires ?? DateTimeOffset.MaxValue) - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new CloudLoginRequiredException();
            var lifetime = Math.Min(TimeSpan.FromHours(1).TotalMilliseconds, Math.Ceiling(remaining.TotalMilliseconds));
            Version = version;
            _started = Environment.TickCount64;
            _expiry = new Timer(_ => expire(), null, TimeSpan.FromMilliseconds(lifetime), Timeout.InfiniteTimeSpan);
        }

        internal bool IsActive
        {
            get
            {
                if (Environment.TickCount64 - _started >= TimeSpan.FromHours(1).TotalMilliseconds) ClearKeys();
                return Keys.Count > 0;
            }
        }

        public void Dispose()
        {
            _expiry?.Dispose();
            _expiry = null;
            ClearKeys();
        }

        private void ClearKeys()
        {
            foreach (var key in Keys.Values) CryptographicOperations.ZeroMemory(key);
            Keys.Clear();
        }
    }
}
