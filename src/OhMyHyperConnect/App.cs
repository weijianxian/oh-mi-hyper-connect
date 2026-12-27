using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;
using Microsoft.Windows.AppLifecycle;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.Diagnostics;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.Transfer;

namespace OhMyHyperConnect;

public sealed partial class App : Application, IXamlMetadataProvider
{
    private readonly XamlControlsXamlMetaDataProvider _controls = new();
    private MainWindow? _window;

    [STAThread]
    public static void Main()
    {
        try
        {
            DiagnosticLog.Info("App", "进程启动。");
            using var protocolTrace = DiagnosticLog.Enabled ? new ProtocolTraceListener() : null;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception error)
                    DiagnosticLog.Exception("App", "未处理的后台异常", error);
                else DiagnosticLog.Error("App", "未处理的后台异常。");
                if (args.IsTerminating) DiagnosticLog.Shutdown();
            };
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                DiagnosticLog.Exception("App", "未观察的任务异常", args.Exception);
                args.SetObserved();
            };
            if (ExplorerMenu.TryHandleMaintenance(Environment.GetCommandLineArgs()[1..])) return;
            // 未打包应用的旧通知可能在进程退出后触发 COM 冷启动。只读通知无需启动或转发。
            if (Environment.GetCommandLineArgs().Skip(1).Any(argument =>
                argument.StartsWith("----AppNotificationActivated:", StringComparison.OrdinalIgnoreCase))) return;

            WinRT.ComWrappersSupport.InitializeComWrappers();
            Start(_ =>
            {
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                new App();
            });
        }
        finally
        {
            DiagnosticLog.Shutdown();
        }
    }

    public IXamlType GetXamlType(Type type) => _controls.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => _controls.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => _controls.GetXmlnsDefinitions();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var instance = AppInstance.FindOrRegisterForKey("OhMyHyperConnect");
            if (!instance.IsCurrent)
            {
                try
                {
                    await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                }
                catch (Exception ex) when (ex is COMException or OperationCanceledException or InvalidOperationException)
                {
                    // 原实例可能在转发期间退出，当前进程仍按次实例结束。
                    DiagnosticLog.Warning("App", $"二次启动转发失败：{ex.GetType().Name}");
                }
                finally
                {
                    Exit();
                }
                return;
            }

            // 应用完成初始化后，交由 WinUI 提供系统控件的模板、样式和主题资源。
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            instance.Activated += OnActivated;
            var account = new XiaomiAccountService();
            var transport = new XiaomiTransferTransport(account);
            var clipboard = new WindowsTextClipboard(dispatcher);
            var notifications = new WindowsPhoneNotifications();
            var cloud = new CloudBridge(new XiaomiCloudDrive(), new WindowsCloudFiles(), new CloudLocationStore());
            _window = new MainWindow(account, deviceCache: account, receiveSettings: account, transport,
                device => new DeviceSession(device, transport, clipboard, () => notifications.Open(device.Name)), cloud,
                deviceNameStore: account, lanAdapterStore: account, showTestNotification: notifications.ShowTest);
            _window.AddNotificationPrivacy(new Views.NotificationPrivacySetting(notifications));
            _window.Closed += (_, _) =>
            {
                instance.Activated -= OnActivated;
                clipboard.Dispose();
                _window = null;
                DiagnosticLog.Info("App", "主窗口已关闭。");
            };
            await _window.InitializeTransferNotificationsAsync(notifications);
            if (_window == null) return;
            DiagnosticLog.Info("App", "主窗口已创建，开始初始化会话。");
            await _window.StartAsync(DesktopLaunch.Parse(Environment.GetCommandLineArgs()[1..]));

            void OnActivated(object? sender, AppActivationArguments activation)
            {
                if (activation.Kind == ExtendedActivationKind.AppNotification) return;
                var launch = DesktopLaunch.FromRedirect(activation);
                if (!launch.Startup) dispatcher.TryEnqueue(() => _window?.ShowLaunch(launch));
            }
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("App", "启动失败", error);
            throw;
        }
    }
}
