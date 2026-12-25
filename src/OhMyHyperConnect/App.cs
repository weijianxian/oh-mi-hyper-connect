using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;
using Microsoft.Windows.AppLifecycle;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.Transfer;

namespace OhMyHyperConnect;

public sealed partial class App : Application, IXamlMetadataProvider
{
    private readonly XamlControlsXamlMetaDataProvider _controls = new();
    private MainWindow? _window;

    [STAThread]
    public static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Start(_ =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
            new App();
        });
    }

    public IXamlType GetXamlType(Type type) => _controls.GetXamlType(type);
    public IXamlType GetXamlType(string fullName) => _controls.GetXamlType(fullName);
    public XmlnsDefinition[] GetXmlnsDefinitions() => _controls.GetXmlnsDefinitions();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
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
        var cloud = new CloudBridge(new XiaomiCloudDrive(), new WindowsCloudFiles(), new CloudLocationStore());
        _window = new MainWindow(account, deviceCache: account, receiveSettings: account, transport,
            device => new DeviceSession(device, transport, clipboard), cloud);
        _window.Closed += (_, _) =>
        {
            instance.Activated -= OnActivated;
            clipboard.Dispose();
            _window = null;
        };
        _window.Activate();

        void OnActivated(object? sender, AppActivationArguments activation)
        {
            dispatcher.TryEnqueue(() =>
            {
                if (_window?.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                {
                    presenter.Restore();
                }
                _window?.Activate();
            });
        }
    }
}
