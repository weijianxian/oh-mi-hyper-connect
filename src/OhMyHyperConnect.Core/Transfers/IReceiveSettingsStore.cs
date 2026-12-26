namespace OhMyHyperConnect.Core.Transfers;

public interface IReceiveSettingsStore
{
    /// <summary>当前 Windows 用户的接收位置，独立于小米账号。</summary>
    Task<string?> LoadReceiveFolderAsync(CancellationToken cancellationToken);

    /// <summary>验证可写并原子保存，成功后返回实际使用的绝对路径。</summary>
    Task<string> SaveReceiveFolderAsync(string folder, CancellationToken cancellationToken);

    /// <summary>随当前 Windows 用户的接收位置生效，缺少偏好时平铺保存。</summary>
    Task<bool> LoadSeparateReceiveFoldersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }

    Task SaveSeparateReceiveFoldersAsync(bool enabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return enabled ? Task.FromException(new NotSupportedException()) : Task.CompletedTask;
    }

    /// <summary>仅对当前小米账号生效，未登录或没有有效偏好时关闭。</summary>
    Task<bool> LoadAutoReceiveAsync(CancellationToken cancellationToken);
    Task SaveAutoReceiveAsync(bool enabled, CancellationToken cancellationToken);
}
