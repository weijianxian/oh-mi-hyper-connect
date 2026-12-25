using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using OhMyHyperConnect.Transfer;

namespace OhMyHyperConnect;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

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

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        instance.Activated += OnActivated;
        var account = new XiaomiAccountService();
        var transport = new XiaomiTransferTransport(account);
        _window = new MainWindow(account, transport);
        _window.Closed += (_, _) =>
        {
            instance.Activated -= OnActivated;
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
