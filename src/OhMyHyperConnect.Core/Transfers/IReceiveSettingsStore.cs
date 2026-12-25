namespace OhMyHyperConnect.Core.Transfers;

public interface IReceiveSettingsStore
{
    /// <summary>当前 Windows 用户的接收位置，独立于小米账号。</summary>
    Task<string?> LoadReceiveFolderAsync(CancellationToken cancellationToken);

    /// <summary>验证可写并原子保存，成功后返回实际使用的绝对路径。</summary>
    Task<string> SaveReceiveFolderAsync(string folder, CancellationToken cancellationToken);

    /// <summary>仅对当前小米账号生效，未登录或没有有效偏好时关闭。</summary>
    Task<bool> LoadAutoReceiveAsync(CancellationToken cancellationToken);
    Task SaveAutoReceiveAsync(bool enabled, CancellationToken cancellationToken);
}
