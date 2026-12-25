namespace OhMyHyperConnect.Core.Transfers;

/// <summary>同账号局域网互传。每次接收调用最多处理一个文件请求。</summary>
public interface ITransferTransport
{
    /// <summary>发现结果是未经认证的端点，仅用于建立接收监听。</summary>
    Task<IReadOnlyList<TransferDevice>> DiscoverAsync(CancellationToken cancellationToken);

    Task SendAsync(
        TransferDevice device,
        IReadOnlyList<string> paths,
        Action<TransferProgress> report,
        CancellationToken cancellationToken);

    /// <summary>
    /// 完成同账号认证后，通过 authenticated 提供可用于发送的设备身份。
    /// 收到清单后调用 confirm，返回本次确认的保存目录，返回 null 表示拒收。
    /// </summary>
    Task<IReadOnlyList<string>> ReceiveAsync(
        TransferDevice device,
        Action<TransferDevice> authenticated,
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm,
        Action<TransferProgress> report,
        CancellationToken cancellationToken);
}
