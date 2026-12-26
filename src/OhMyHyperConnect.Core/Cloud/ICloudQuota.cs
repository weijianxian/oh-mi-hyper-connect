namespace OhMyHyperConnect.Core.Cloud;

public sealed record CloudQuotaDetail(string Name, long UsedBytes);

/// <summary>小米云服务共享空间。套餐变更后已用量可能超过当前配额。</summary>
public sealed record CloudQuota(long TotalBytes, long UsedBytes, long? DriveBytes = null)
{
    public long FreeBytes => Math.Max(0, TotalBytes - UsedBytes);

    // 服务可能只返回部分分类，已用总量以 UsedBytes 为准。
    public IReadOnlyList<CloudQuotaDetail> Details { get; init; } = [];
    public bool HasMoreDetails { get; init; }
}

/// <summary>当前授权可选的账号容量查询，独立于本地同步目录。</summary>
public interface ICloudQuota
{
    Task<CloudQuota> GetQuotaAsync(CancellationToken cancellationToken);
}
