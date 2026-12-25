// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client/XiaomiLyraIdentity.cs).
// 本地恢复与在线资料查询分开，双身份一次提交，退出与登录提交互斥。
using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiAccountService : ITransferAccount, IDeviceCache
{
    private const int MaxProtectedFileBytes = 1024 * 1024;

    private sealed record PendingRegistration(
        XiaomiCredentials Credentials, string Issuer, XiaomiDeviceIdentity Sender);

    private readonly string _directory;
    private readonly string _sessionPath;
    private readonly string _devicesPath;
    private readonly Func<CookieContainer?, HttpMessageHandler> _createHandler;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _signIn;
    private byte[]? _pendingRegistration;
    private string? _profileUserId;
    private long _revision;

    public XiaomiAccountService() : this(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OhMyHyperConnect", "Account"),
        XiaomiAccountClient.CreateHandler)
    {
    }

    internal XiaomiAccountService(string directory, Func<CookieContainer?, HttpMessageHandler> createHandler)
    {
        _directory = directory;
        _sessionPath = Path.Combine(directory, "session.dpapi");
        _devicesPath = Path.Combine(directory, "devices.dpapi");
        _createHandler = createHandler;
    }

    public async Task<bool> RestoreAsync(CancellationToken cancellationToken)
    {
        using var account = await LoadAsync(receive: false, verifyBoth: true, cancellationToken);
        return account is not null;
    }

    private (string? UserId, long Revision) CurrentAccount()
    {
        lock (_gate)
            return (_profileUserId, _revision);
    }

    public async Task<AccountProfile?> GetProfileAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = CurrentAccount();
        if (account.UserId is null)
            return null;

        var profile = await XiaomiProfileClient.FetchAsync(_createHandler(null), account.UserId, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return account == CurrentAccount() ? profile : null;
    }

    internal async Task<XiaomiLyraAccount> OpenAsync(bool receive, CancellationToken cancellationToken) =>
        await LoadAsync(receive, verifyBoth: false, cancellationToken)
        ?? throw new InvalidOperationException("本地小米会话不可用，请重新扫码登录。");

    private async Task<XiaomiLyraAccount?> LoadAsync(
        bool receive, bool verifyBoth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long revision;
        lock (_gate)
        {
            revision = _revision;
            if (verifyBoth)
                _profileUserId = null;
        }

        try
        {
            using var session = await ReadProtectedAsync<XiaomiSession>(_sessionPath, cancellationToken)
                .ConfigureAwait(false);
            if (session is null)
                return null;
            if (verifyBoth)
            {
                using var other = session.Open(_directory, !receive);
            }

            var account = session.Open(_directory, receive);
            lock (_gate)
            {
                if (revision == _revision && !cancellationToken.IsCancellationRequested)
                {
                    if (verifyBoth)
                        _profileUserId = account.Uid;
                    return account;
                }
            }
            account.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or
            EndOfStreamException or InvalidDataException or CryptographicException or JsonException or
            AsnContentException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    public async Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(showQrCode);
        cancellationToken.ThrowIfCancellationRequested();
        using var login = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        byte[]? pending;
        lock (_gate)
        {
            if (_signIn is not null)
                throw new InvalidOperationException("正在登录小米账号，请等待本次登录完成。");
            _signIn = login;
            pending = _pendingRegistration;
            _pendingRegistration = null;
        }

        try
        {
            await RegisterAsync(showQrCode, pending, login.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!login.IsCancellationRequested)
        {
            throw new TimeoutException("连接小米账号服务超时，请重试。");
        }
        catch (HttpRequestException)
        {
            login.Token.ThrowIfCancellationRequested();
            throw new HttpRequestException("无法连接小米账号服务，请检查网络后重试。");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or FormatException or
            CryptographicException or AsnContentException or ArgumentException)
        {
            login.Token.ThrowIfCancellationRequested();
            throw new InvalidDataException("小米登录凭据或设备证书无效，请重新登录。");
        }
        finally
        {
            lock (_gate)
                _signIn = null;
        }
    }

    private async Task RegisterAsync(
        Func<ReadOnlyMemory<byte>, Task> showQrCode, byte[]? pending, CancellationToken cancellationToken)
    {
        using var client = new XiaomiAccountClient(_createHandler);
        var retry = pending is null ? null : XiaomiSessionProtection.Unprotect<PendingRegistration>(pending);
        using var credentials = retry?.Credentials ??
            await client.LoginAsync(showQrCode, cancellationToken).ConfigureAwait(false);
        var issuer = retry?.Issuer ?? await client.GetIssuerAsync(credentials, cancellationToken).ConfigureAwait(false);
        using var sender = retry?.Sender ??
            await client.RegisterAsync(credentials, receive: false, cancellationToken).ConfigureAwait(false);
        using var senderAccount = XiaomiLyraAccount.Open(_directory, credentials.UserId, issuer, sender, receive: false);

        var registration = retry ?? new PendingRegistration(credentials, issuer, sender);
        using var receiver = await RegisterReceiverAsync(client, registration, pending, cancellationToken)
            .ConfigureAwait(false);
        using var receiverAccount = XiaomiLyraAccount.Open(_directory, credentials.UserId, issuer, receiver, receive: true);
        cancellationToken.ThrowIfCancellationRequested();
        var session = new XiaomiSession(credentials.UserId, issuer, sender, receiver);
        await SaveAsync(session, cancellationToken).ConfigureAwait(false);
    }

    private async Task<XiaomiDeviceIdentity> RegisterReceiverAsync(
        XiaomiAccountClient client, PendingRegistration registration, byte[]? pending, CancellationToken cancellationToken)
    {
        try
        {
            return await client.RegisterAsync(registration.Credentials, receive: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } ||
                (pending is not null && error is InvalidDataException))
                throw new InvalidDataException("接收身份授权失败，请重新扫码登录。");

            // 仅在本次进程内保留受保护的待注册身份，下次用户点击登录时续试。
            var encrypted = pending ?? XiaomiSessionProtection.Protect(registration);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _pendingRegistration = encrypted;
            }
            if (error is OperationCanceledException)
                throw new TimeoutException("接收身份注册超时，请重试。");
            throw new InvalidDataException("接收身份注册失败，请重试。");
        }
    }

    private static async Task<T?> ReadProtectedAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        // 允许退出或原子替换旧文件，调用方在读取完成后核对登录会话。
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        var length = file.Length;
        if (length is <= 0 or > MaxProtectedFileBytes)
            return null;
        var encrypted = new byte[length];
        await file.ReadExactlyAsync(encrypted, cancellationToken).ConfigureAwait(false);
        return XiaomiSessionProtection.Unprotect<T>(encrypted);
    }

    private Task SaveAsync(XiaomiSession session, CancellationToken cancellationToken) =>
        WriteProtectedAsync(_sessionPath, session, temporary =>
        {
            File.Move(temporary, _sessionPath, overwrite: true);
            _profileUserId = session.Uid;
            _revision++;
        }, cancellationToken);

    private async Task WriteProtectedAsync<T>(
        string path, T value, Action<string> commit, CancellationToken cancellationToken)
    {
        var encrypted = XiaomiSessionProtection.Protect(value);
        if (encrypted.Length > MaxProtectedFileBytes)
            throw new InvalidDataException("本地账号数据过大。");
        Directory.CreateDirectory(_directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, encrypted, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                commit(temporary);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void SignOut()
    {
        lock (_gate)
        {
            _signIn?.Cancel();
            _pendingRegistration = null;
            _profileUserId = null;
            _revision++;
            try
            {
                DeleteAccountFile(_sessionPath);
            }
            finally
            {
                DeleteAccountFile(_devicesPath);
            }
        }
    }

    private static void DeleteAccountFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // 从未保存过账号数据。
        }
    }
}
