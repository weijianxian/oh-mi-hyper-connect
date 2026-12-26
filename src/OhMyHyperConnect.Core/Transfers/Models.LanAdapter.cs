namespace OhMyHyperConnect.Core.Transfers;

public sealed record LanAdapter(string Id, string Name, string Addresses);

public sealed record LanAdapterSettings(
    string? SelectedId, IReadOnlyList<LanAdapter> Available, bool ReadFailed = false);

public interface ILanAdapterStore
{
    Task<LanAdapterSettings> LoadLanAdaptersAsync(CancellationToken cancellationToken);

    /// <summary>按 Windows 用户记忆网卡标识。传入 null 恢复自动选择。</summary>
    Task<LanAdapterSettings> SaveLanAdapterAsync(string? adapterId, CancellationToken cancellationToken);
}

public sealed class LanAdapterException(string message) : IOException(message);
