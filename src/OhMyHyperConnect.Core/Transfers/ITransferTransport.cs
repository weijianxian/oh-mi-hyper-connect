namespace OhMyHyperConnect.Core.Transfers;

/// <summary>清单确认时选定的实际路径。独立目录须独占新建，禁止复用同名目录。</summary>
public sealed record ReceiveDestination(string Directory, bool CreateNew)
{
    public static Func<IReadOnlyList<TransferFile>, Task<ReceiveDestination?>> FromFolder(
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm) =>
        async files => (await confirm(files)) is { } path ? new ReceiveDestination(path, false) : null;
}

public sealed class ReceiveFolderException() : IOException("无法新建接收文件夹，请检查同名项、目录链接和写入权限。");

/// <summary>同账号局域网互传。每次接收调用最多处理一个文件请求。</summary>
public interface ITransferTransport
{
    /// <summary>发现结果是未经认证的端点，仅用于建立接收监听。</summary>
    Task<IReadOnlyList<TransferDevice>> DiscoverAsync(CancellationToken cancellationToken);

    /// <summary>缓存只补充本轮未广播的候选。支持重连的适配器须重新核对网络和证书身份。</summary>
    Task<IReadOnlyList<TransferDevice>> DiscoverAsync(IReadOnlyList<RememberedDevice> remembered,
        CancellationToken cancellationToken) => DiscoverAsync(cancellationToken);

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

    /// <summary>旧适配器可继续平铺接收，无法保证独占创建时终止本批。</summary>
    Task<IReadOnlyList<string>> ReceiveBatchAsync(
        TransferDevice device,
        Action<TransferDevice> authenticated,
        Func<IReadOnlyList<TransferFile>, Task<ReceiveDestination?>> confirm,
        Action<TransferProgress> report,
        CancellationToken cancellationToken) =>
        ReceiveAsync(device, authenticated, async files =>
        {
            var destination = await confirm(files);
            if (destination?.CreateNew == true) throw new ReceiveFolderException();
            return destination?.Directory;
        }, report, cancellationToken);
}
