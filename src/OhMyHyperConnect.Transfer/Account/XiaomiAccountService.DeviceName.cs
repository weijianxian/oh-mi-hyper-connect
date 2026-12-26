using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiAccountService : IDeviceNameStore
{
    private sealed record DeviceNamePreference(string DeviceName);

    private readonly SemaphoreSlim _deviceNameGate = new(1, 1);
    private LocalDeviceName? _deviceName;
    private string DeviceNamePath => Path.Combine(_directory, "device-name.dpapi");

    private static string DefaultDeviceName()
    {
        const string fallback = "Windows PC";
        try
        {
            var name = Environment.MachineName;
            return LocalDeviceName.ValidationError(name) is null ? name.Trim() : fallback;
        }
        catch (InvalidOperationException) { return fallback; }
    }

    public async Task<LocalDeviceName> LoadDeviceNameAsync(CancellationToken cancellationToken)
    {
        // 设置页、PC 主连接和 OTHER_PC 监听共用同一个已提交的快照。
        await _deviceNameGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_deviceName != null) return _deviceName;
            var defaultName = DefaultDeviceName();
            try
            {
                var saved = await ReadProtectedAsync<DeviceNamePreference>(DeviceNamePath, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (saved == null || LocalDeviceName.ValidationError(saved.DeviceName) != null)
                    return new(defaultName, ReadFailed: true);
                return _deviceName = new(defaultName, saved.DeviceName.Trim());
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _deviceName = new(defaultName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or CryptographicException or JsonException or ArgumentException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new(defaultName, ReadFailed: true);
            }
        }
        finally { _deviceNameGate.Release(); }
    }

    public async Task<LocalDeviceName> SaveDeviceNameAsync(string? name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (name != null && LocalDeviceName.ValidationError(name) is { } error)
            throw new ArgumentException(error, nameof(name));

        await _deviceNameGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = DeviceNamePath;
            var next = new LocalDeviceName(DefaultDeviceName(), name?.Trim());
            cancellationToken.ThrowIfCancellationRequested();
            if (next.CustomName == null)
            {
                // 移除覆盖值，后续启动继续跟随 Windows 计算机名。
                DeleteAccountFile(path);
            }
            else
            {
                await WriteProtectedAsync(path, new DeviceNamePreference(next.CustomName),
                    temporary => File.Move(temporary, path, overwrite: true), cancellationToken).ConfigureAwait(false);
            }
            return _deviceName = next;
        }
        finally { _deviceNameGate.Release(); }
    }
}
