// SPDX-License-Identifier: GPL-2.0-only
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiAccountService
{
    private long _nextDeviceWrite;
    private long _committedDeviceWrite;

    private sealed record DeviceCacheFile(string Uid, RememberedDevice[] Devices, string? SelectedId)
    {
        internal bool IsValid()
        {
            if (Devices is null || Devices.Length > DeviceCacheSnapshot.MaxDevices)
                return false;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in Devices)
            {
                if (device is null || string.IsNullOrWhiteSpace(device.StableId) ||
                    string.IsNullOrWhiteSpace(device.Name) || device.Name.Any(char.IsControl) ||
                    !ids.Add(device.StableId))
                    return false;

                // 旧缓存缺少两个通知字段。关闭后仍可保留选择，开启时必须有有效的应用列表。
                if (device.NotificationPackages is { } packages)
                {
                    if (!NotificationApps.IsValid(packages)) return false;
                }
                else if (device.NotificationsEnabled) return false;
            }
            return SelectedId is null || ids.Contains(SelectedId);
        }
    }

    public async Task<DeviceCacheSnapshot?> LoadDevicesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var account = CurrentAccount();
        if (account.UserId is null)
            return null;

        try
        {
            var cache = await ReadProtectedAsync<DeviceCacheFile>(_devicesPath, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (cache is null || cache.Uid != account.UserId || !cache.IsValid())
                return null;

            var snapshot = new DeviceCacheSnapshot(Array.AsReadOnly(cache.Devices), cache.SelectedId);
            return account == CurrentAccount() ? snapshot : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidDataException or CryptographicException or JsonException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    public async Task SaveDevicesAsync(DeviceCacheSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        string userId;
        long revision;
        long write;
        lock (_gate)
        {
            if (_profileUserId is null)
                return;
            userId = _profileUserId;
            revision = _revision;
            write = ++_nextDeviceWrite;
        }

        var cache = new DeviceCacheFile(userId, snapshot.Devices.ToArray(), snapshot.SelectedId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!cache.IsValid())
            throw new ArgumentException("设备缓存中的设备列表或选中项无效。", nameof(snapshot));

        await WriteProtectedAsync(_devicesPath, cache, temporary =>
        {
            // 与退出共用提交锁。只有成功提交的新快照才能阻止较早的写入。
            if (revision != _revision || userId != _profileUserId || write <= _committedDeviceWrite)
                return;

            File.Move(temporary, _devicesPath, overwrite: true);
            _committedDeviceWrite = write;
        }, cancellationToken).ConfigureAwait(false);
    }
}
