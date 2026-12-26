using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.Windows.AppNotifications;

namespace OhMyHyperConnect.Devices;

internal sealed partial class WindowsPhoneNotifications
{
    private static readonly string TransferMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OhMyHyperConnect", "TransferNotifications.enabled");

    // 撤回凭据独立于一次性点击参数。即使按钮已被点击或回调已淘汰，仍可定位原来的横幅。
    internal readonly record struct TransferReceipt(string Group, string Tag);
    private sealed record TransferAction(TransferReceipt Receipt, string OpenKey, string? CopyKey, DateTimeOffset Expires,
        Action<DateTimeOffset> Open, Action<DateTimeOffset>? Copy);

    private readonly List<TransferAction> _transferActions = [];
    private (AppNotificationManager Manager, string Name)? _transferGroup;

    internal Task<(bool Enabled, bool Readable)> ReadTransferSettingAsync() =>
        Task.Run(() => ReadMarker(TransferMarker, fallback: false));

    internal Task SetTransferSettingAsync(bool enabled) => Task.Run(() =>
    {
        lock (_gate) WriteMarker(TransferMarker, enabled);
    });

    // 调用方按登录会话串行投递与清理。首条横幅才持有注册，保留到关闭开关或退出登录。
    internal Task<TransferReceipt> ShowTransferAsync(string title, string summary, bool openFolder,
        Action<DateTimeOffset> activate, Action<DateTimeOffset>? copy, CancellationToken token) => Task.Run(() =>
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_transferGroup is not { } group)
            {
                var name = RandomNumberGenerator.GetHexString(16);
                group = (Acquire(), name);
                _transferGroup = group;
            }
            else EnsureEnabled(group.Manager);

            var receipt = new TransferReceipt(group.Name, RandomNumberGenerator.GetHexString(16));
            var key = RandomNumberGenerator.GetHexString(32);
            var copyKey = openFolder && copy != null ? RandomNumberGenerator.GetHexString(32) : null;
            var expires = DateTimeOffset.UtcNow.AddHours(1);
            var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", title));
            if (!Privacy.Hidden)
                binding.Add(new XElement("text", PlainText(summary, 96).Replace('\r', ' ').Replace('\n', ' ')));
            binding.Add(new XElement("text", openFolder ? "点击打开本次接收文件夹" : "点击查看传输记录"));
            var toast = new XElement("toast", new XAttribute("launch", key), new XElement("visual", binding));
            if (copyKey != null)
                toast.Add(new XElement("actions", new XElement("action",
                    new XAttribute("content", "复制文件"), new XAttribute("arguments", copyKey))));
            var notification = new AppNotification(toast.ToString(SaveOptions.DisableFormatting))
            {
                Group = receipt.Group, Tag = receipt.Tag, Expiration = expires, ExpiresOnReboot = true
            };

            token.ThrowIfCancellationRequested();
            var action = new TransferAction(receipt, key, copyKey, expires, activate, copy);
            lock (_transferActions) _transferActions.Add(action);
            try { Submit(group.Manager, notification); }
            catch
            {
                lock (_transferActions) _transferActions.Remove(action);
                throw;
            }
            lock (_transferActions)
            {
                var now = DateTimeOffset.UtcNow;
                _transferActions.RemoveAll(entry => entry.Expires <= now);
                if (_transferActions.Count > 64) _transferActions.RemoveAt(0);
            }
            return receipt;
        }
    }, token);

    internal Task RemoveTransferNotificationAsync(TransferReceipt receipt, CancellationToken session) => Task.Run(() =>
    {
        AppNotificationManager manager;
        lock (_gate)
        {
            if (session.IsCancellationRequested || _transferGroup is not { } group || group.Name != receipt.Group)
                return Task.CompletedTask;
            manager = group.Manager;
            lock (_transferActions) _transferActions.RemoveAll(entry => entry.Receipt == receipt);
        }
        return RemoveTransferToastAsync(manager, receipt, session);
    });

    // 调用方在整组注销前等待单条撤回，等待系统响应期间允许手机通知和隐私设置继续使用共享锁。
    private static async Task RemoveTransferToastAsync(AppNotificationManager manager, TransferReceipt receipt,
        CancellationToken session)
    {
        try
        {
            try { await manager.RemoveByTagAndGroupAsync(receipt.Tag, receipt.Group); }
            catch (Exception)
            {
                await Task.Delay(250, session);
                await manager.RemoveByTagAndGroupAsync(receipt.Tag, receipt.Group);
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"撤回互传通知失败（0x{error.HResult:X8}）。");
        }
    }

    internal Task ShowTransferCopyResultAsync(string? error, CancellationToken token) => Task.Run(() =>
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_transferGroup is not { } group) return;
            EnsureEnabled(group.Manager);
            // 操作反馈只包含固定提示，复用本次登录的通知组，不再注册点击操作。
            var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", error == null ? "已复制文件" : "复制文件失败"),
                new XElement("text", error ?? "可在文件资源管理器中粘贴。"));
            var toast = new XElement("toast", new XElement("visual", binding));
            token.ThrowIfCancellationRequested();
            Submit(group.Manager, new AppNotification(toast.ToString(SaveOptions.DisableFormatting))
            {
                Group = group.Name, Tag = "CopyResult", Expiration = DateTimeOffset.UtcNow.AddMinutes(1),
                ExpiresOnReboot = true
            });
        }
    }, token);

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        // 正文和按钮使用独立的随机值。任一命中即同时撤销两者，避免重复激活和跨操作重放。
        try
        {
            if (args.Argument is not { Length: 32 } key) return;
            TransferAction? action;
            lock (_transferActions)
            {
                action = _transferActions.Find(entry => entry.OpenKey == key || entry.CopyKey == key);
                if (action == null) return;
                _transferActions.Remove(action);
            }
            if (action.Expires <= DateTimeOffset.UtcNow) return;
            var invoke = action.OpenKey == key ? action.Open : action.Copy;
            invoke?.Invoke(action.Expires);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"处理互传通知失败（0x{error.HResult:X8}）。");
        }
    }

    internal Task ClearTransferNotificationsAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            lock (_transferActions) _transferActions.Clear();
            if (_transferGroup is not { } group) return Task.CompletedTask;
            _transferGroup = null;
            return CloseAsync(group.Manager, group.Name);
        }
    });
}
