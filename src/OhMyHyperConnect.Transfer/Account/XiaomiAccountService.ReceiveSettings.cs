using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiAccountService : IReceiveSettingsStore
{
    private sealed record AutoReceivePreference(string Uid, bool Enabled);
    private sealed record ReceiveFoldersPreference(bool Separate);
    private readonly SemaphoreSlim _receiveSettingsWrites = new(1, 1);
    private string ReceiveFolderPath => Path.Combine(_directory, "receive-folder.dpapi");
    private string SeparateReceiveFoldersPath => Path.Combine(_directory, "separate-receive-folders.dpapi");

    private string AutoReceivePath(string userId)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userId)));
        return Path.Combine(_directory, $"auto-receive-{key}.dpapi");
    }

    public async Task<string?> LoadReceiveFolderAsync(CancellationToken cancellationToken)
    {
        // 启动时盘符可能暂不可用，仍保留用户选定的路径。
        var folder = await LoadSettingAsync<string>(ReceiveFolderPath, cancellationToken).ConfigureAwait(false);
        return folder is not null && Path.IsPathFullyQualified(folder) && !folder.Contains('\0') ? folder : null;
    }

    public async Task<string> SaveReceiveFolderAsync(string folder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder))
            throw new ArgumentException("请选择绝对路径。", nameof(folder));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        // 选择器允许选中只读目录，先用独占、关闭即删除的空文件验证接收权限。
        var probe = Path.Combine(path, $".{Guid.NewGuid():N}.tmp");
        using var handle = File.OpenHandle(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            FileOptions.DeleteOnClose);
        await SaveSettingAsync(ReceiveFolderPath, path, null, cancellationToken).ConfigureAwait(false);
        return path;
    }

    public async Task<bool> LoadSeparateReceiveFoldersAsync(CancellationToken cancellationToken)
    {
        var setting = await LoadSettingAsync<ReceiveFoldersPreference>(SeparateReceiveFoldersPath, cancellationToken)
            .ConfigureAwait(false);
        return setting?.Separate == true;
    }

    public Task SaveSeparateReceiveFoldersAsync(bool enabled, CancellationToken cancellationToken) =>
        SaveSettingAsync(SeparateReceiveFoldersPath, new ReceiveFoldersPreference(enabled), null, cancellationToken);

    public async Task<bool> LoadAutoReceiveAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = CurrentAccount();
        if (account.UserId is null) return false;
        var setting = await LoadSettingAsync<AutoReceivePreference>(AutoReceivePath(account.UserId), cancellationToken)
            .ConfigureAwait(false);
        return setting is { Enabled: true } && setting.Uid == account.UserId && account == CurrentAccount();
    }

    public Task SaveAutoReceiveAsync(bool enabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = CurrentAccount();
        if (account.UserId is null) throw new InvalidOperationException("请先登录小米账号。");
        return SaveSettingAsync(AutoReceivePath(account.UserId), new AutoReceivePreference(account.UserId, enabled),
            account.Revision, cancellationToken);
    }

    private static async Task<T?> LoadSettingAsync<T>(string path, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return await ReadProtectedAsync<T>(path, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task SaveSettingAsync<T>(string path, T value, long? accountRevision, CancellationToken token)
    {
        await _receiveSettingsWrites.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await WriteProtectedAsync(path, value, temporary =>
            {
                // 与登录、退出共用提交锁，旧会话的写入不能在切换账号后生效。
                if (accountRevision != null && (accountRevision != _revision || _profileUserId is null))
                    throw new InvalidOperationException("小米账号已切换。");
                File.Move(temporary, path, overwrite: true);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _receiveSettingsWrites.Release();
        }
    }
}
