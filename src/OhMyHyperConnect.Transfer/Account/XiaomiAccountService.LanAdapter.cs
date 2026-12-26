using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiAccountService : ILanAdapterStore
{
    private sealed record LanPreference(string? Id);
    private readonly SemaphoreSlim _lanAdapterGate = new(1, 1);
    private LanPreference? _lanPreference;
    private string LanAdapterPath => Path.Combine(_directory, "lan-adapter.dpapi");

    // 只有缺少偏好文件才默认自动选择。读取失败时等待用户重选，避免悄悄扩大搜索范围。
    internal async Task<string?> LoadLanAdapterIdAsync(CancellationToken cancellationToken)
    {
        await _lanAdapterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_lanPreference != null) return _lanPreference.Id;
            try
            {
                var saved = await ReadProtectedAsync<LanPreference>(LanAdapterPath, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (saved?.Id is not { Length: > 0 and <= 256 } id || string.IsNullOrWhiteSpace(id) ||
                    id.Any(char.IsControl)) throw new InvalidDataException();
                _lanPreference = saved;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _lanPreference = new(null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or CryptographicException or JsonException or ArgumentException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new LanAdapterException("无法读取局域网网卡设置，请在设置中重新选择网卡。");
            }
            return _lanPreference.Id;
        }
        finally { _lanAdapterGate.Release(); }
    }

    public async Task<LanAdapterSettings> LoadLanAdaptersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var available = XiaomiLyraDiscovery.GetLanAdapters();
        try
        {
            var id = await LoadLanAdapterIdAsync(cancellationToken).ConfigureAwait(false);
            return new(id, available);
        }
        catch (LanAdapterException)
        {
            return new(null, available, ReadFailed: true);
        }
    }

    public async Task<LanAdapterSettings> SaveLanAdapterAsync(string? adapterId, CancellationToken cancellationToken)
    {
        await _lanAdapterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = XiaomiLyraDiscovery.GetLanAdapters();
            if (adapterId != null && !available.Any(item =>
                string.Equals(item.Id, adapterId, StringComparison.OrdinalIgnoreCase)))
                throw new LanAdapterException(XiaomiLyraDiscovery.AdapterUnavailable);

            var next = new LanPreference(adapterId);
            var path = LanAdapterPath;
            cancellationToken.ThrowIfCancellationRequested();
            if (adapterId == null) DeleteAccountFile(path);
            else await WriteProtectedAsync(path, next, temporary => File.Move(temporary, path, overwrite: true),
                cancellationToken).ConfigureAwait(false);
            _lanPreference = next;
            return new(adapterId, available);
        }
        finally { _lanAdapterGate.Release(); }
    }
}
