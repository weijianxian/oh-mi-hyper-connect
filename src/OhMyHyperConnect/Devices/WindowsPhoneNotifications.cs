using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Windows.AppNotifications;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Devices;

/// <summary>主实例按需注册一次。手机订阅和文件互传各自持有通知组，最后一组清理后注销。</summary>
internal sealed partial class WindowsPhoneNotifications
{
    private const string UnsupportedMessage = "当前环境不支持 Windows 通知，请以普通用户身份重新运行应用。";
    private static readonly string HideContentMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhMyHyperConnect", "Notifications.hide-content");
    private readonly Lock _gate = new();
    private AppNotificationManager? _manager;
    private int _sessions;
    private (bool Hidden, bool Readable)? _privacy;

    // 设置页和所有设备会话共用本机偏好。读取失败时保持隐藏，避免下一条通知悄悄恢复预览。
    private (bool Hidden, bool Readable) Privacy => _privacy ??= ReadMarker(HideContentMarker, fallback: true);

    private static (bool Enabled, bool Readable) ReadMarker(string path, bool fallback)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return (fallback, false);
            return (true, true);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (false, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (fallback, false);
        }
    }

    private static void WriteMarker(string path, bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var marker = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write);
        }
        else File.Delete(path);
    }

    internal Task<(bool Hidden, bool Readable)> ReadPrivacyAsync() => Task.Run(() =>
    {
        lock (_gate) return Privacy;
    });

    internal Task SetHideContentAsync(bool hidden) => Task.Run(() =>
    {
        lock (_gate)
        {
            WriteMarker(HideContentMarker, hidden);
            _privacy = (hidden, true);
        }
    });

    internal IPhoneNotificationSink Open(string deviceName)
    {
        var group = RandomNumberGenerator.GetHexString(16);
        return new Session(this, Acquire(), group, deviceName);
    }

    internal void ShowTest()
    {
        // 使用与手机通知相同的注册和提交流程。独立分组和固定标识使重复测试替换前一条。
        var manager = Acquire();
        try
        {
            Submit(manager, new AppNotification("""
                <toast><visual><binding template="ToastGeneric">
                  <text>通知测试</text>
                  <text>这条通知来自当前电脑。</text>
                </binding></visual></toast>
                """)
            {
                Group = "LocalTest", Tag = "Test", Expiration = DateTimeOffset.UtcNow.AddMinutes(1),
                ExpiresOnReboot = true
            });
        }
        finally { Release(); }
    }

    private AppNotificationManager Acquire()
    {
        lock (_gate)
        {
            try
            {
                _manager ??= Register();
                EnsureEnabled(_manager);
                _sessions++;
                return _manager;
            }
            catch (Exception error) when (error is not NotificationUnavailableException)
            {
                throw new NotificationUnavailableException($"启用 Windows 通知失败（0x{error.HResult:X8}），请重启应用后重试。");
            }
            finally
            {
                // 首次注册成功但通知权限被禁用时，也要撤销本次注册。
                if (_sessions == 0) Unregister();
            }
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            if (--_sessions == 0) Unregister();
        }
    }

    private AppNotificationManager Register()
    {
        if (!AppNotificationManager.IsSupported())
            throw new NotificationUnavailableException(UnsupportedMessage);

        // 先订阅再注册，Windows 才会将点击送回当前进程。
        var manager = AppNotificationManager.Default;
        manager.NotificationInvoked += OnNotificationInvoked;
        try
        {
            manager.Register();
            return manager;
        }
        catch (Exception error)
        {
            manager.NotificationInvoked -= OnNotificationInvoked;
            throw new NotificationUnavailableException($"注册 Windows 通知失败（0x{error.HResult:X8}），请重启应用后重试。");
        }
    }

    private static void EnsureEnabled(AppNotificationManager manager)
    {
        AppNotificationSetting setting;
        try { setting = manager.Setting; }
        catch (Exception error)
        {
            throw new NotificationUnavailableException($"读取 Windows 通知设置失败（0x{error.HResult:X8}），请重新开启同步。");
        }

        if (setting == AppNotificationSetting.Enabled) return;
        throw new NotificationUnavailableException(setting switch
        {
            AppNotificationSetting.DisabledForApplication => "请在 Windows 通知设置中允许本应用发送通知，再重新开启同步。",
            AppNotificationSetting.DisabledForUser => "请打开 Windows 通知总开关，再重新开启同步。",
            AppNotificationSetting.DisabledByGroupPolicy => "组策略已禁用 Windows 通知，请联系管理员。",
            AppNotificationSetting.DisabledByManifest => "应用清单已禁用通知，请联系应用开发者。",
            AppNotificationSetting.Unsupported => UnsupportedMessage,
            _ => "无法确认 Windows 通知权限，请检查系统通知设置后重新开启同步。"
        });
    }

    private void Unregister()
    {
        if (_manager is not { } manager) return;
        _manager = null;
        try { manager.Unregister(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning($"注销 Windows 通知失败（0x{error.HResult:X8}）。"); }
        finally { manager.NotificationInvoked -= OnNotificationInvoked; }
    }

    private async Task CloseAsync(AppNotificationManager manager, string group)
    {
        try
        {
            try { await manager.RemoveByGroupAsync(group); }
            catch (Exception)
            {
                await Task.Delay(250);
                await manager.RemoveByGroupAsync(group);
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning($"清除 Windows 通知组失败（0x{error.HResult:X8}）。");
        }
        finally { Release(); }
    }

    private static void Submit(AppNotificationManager manager, AppNotification toast)
    {
        try
        {
            manager.Show(toast);
            if (toast.Id != 0) return;
        }
        catch (Exception error)
        {
            throw new NotificationDisplayException($"提交 Windows 通知失败（0x{error.HResult:X8}），请检查 Windows 通知设置。");
        }
        throw new NotificationDisplayException("Windows 未确认接收通知，请检查 Windows 通知设置。");
    }

    private sealed class Session(WindowsPhoneNotifications owner, AppNotificationManager manager, string group,
        string deviceName)
        : IPhoneNotificationSink
    {
        private Task? _cleanup;

        public void Show(PhoneNotification notification)
        {
            // 与开关写入串行，确保开启隐藏后没有已经组装的明文仍在等待提交。
            lock (owner._gate)
            {
                if (_cleanup != null) return;
                EnsureEnabled(manager);
                AppNotification toast;
                try
                {
                    toast = CreateNotification(notification, group, deviceName, owner.Privacy.Hidden);
                }
                catch (Exception error)
                {
                    throw new NotificationDisplayException($"构建 Windows 通知失败（0x{error.HResult:X8}），请在手机上查看此条通知。");
                }
                Submit(manager, toast);
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                return new ValueTask(_cleanup ??= owner.CloseAsync(manager, group));
            }
        }
    }

    private static AppNotification CreateNotification(PhoneNotification notification, string group, string deviceName,
        bool hideContent)
    {
        // 外部文本只写入文本节点，模板中没有启动参数、链接或操作。
        var source = NotificationAppNames.Presets.GetValueOrDefault(notification.PackageName, notification.PackageName);
        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
            new XElement("text", $"{source} · {PlainText(deviceName, 64)}"));
        if (hideContent)
        {
            binding.Add(new XElement("text", "收到一条新通知"));
        }
        else
        {
            var title = PlainText(notification.Title, 128).Trim();
            var content = PlainText(notification.Content, 320).Trim();
            if (title.Length > 0 && title != source) binding.Add(new XElement("text", title));
            if (content.Length > 0 && content != title) binding.Add(new XElement("text", content));
        }
        var toast = new XElement("toast", new XElement("visual", binding));
        // 更新只替换同一设备、同一应用、同一标识的通知；即使上游传入短标识也只提交摘要。
        var tag = SHA256.HashData(Encoding.UTF8.GetBytes($"{notification.PackageName}\0{notification.Tag}"));
        return new AppNotification(toast.ToString(SaveOptions.DisableFormatting))
        {
            Group = group,
            Tag = Convert.ToHexString(tag, 0, 8),
            Expiration = DateTimeOffset.UtcNow.AddHours(1),
            ExpiresOnReboot = true
        };
    }

    // 为 XML 转义预留空间，按完整 Unicode 字符截断，避免单条异常文本中断订阅。
    private static string PlainText(string value, int limit)
    {
        var text = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value)) continue;
            if (text.Length + rune.Utf16SequenceLength > limit) return text.Append('…').ToString();
            text.Append(rune);
        }
        return text.ToString();
    }
}
