using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private static readonly string TrayPreference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhMyHyperConnect", "Tray.enabled");
    private const string TrayUnavailable = "无法添加托盘图标，关闭主窗口将退出应用。";
    private TrayIcon? _tray;
    private Task _saveTray = Task.CompletedTask;
    private Task _saveShortcut = Task.CompletedTask;

    internal void ShowLaunch(DesktopLaunch launch)
    {
        if (_closing) return;
        HandleExplorerLaunch(launch);
    }

    private async Task InitializeShortcutsAsync()
    {
        await InitializeAsync(_settings.StartAtLogin, UserShortcut.Login, "启动");
        await InitializeAsync(_settings.SendTo, UserShortcut.SendTo, "发送到");

        async Task InitializeAsync(ToggleSwitch toggle, UserShortcut shortcut, string folder)
        {
            if (_closing) return;
            try
            {
                var enabled = await Task.Run(shortcut.IsEnabled);
                if (_closing) return;
                toggle.IsOn = enabled;
                toggle.IsEnabled = true;
                toggle.Toggled += Shortcut_Toggled;
            }
            catch (Exception)
            {
                if (!_closing) Views.Ui.Tip(toggle, $"请检查“{folder}”目录中已有的同名快捷方式。");
            }
        }
    }

    private async void Shortcut_Toggled(object sender, RoutedEventArgs args)
    {
        if (_closing || sender is not ToggleSwitch { IsEnabled: true } toggle) return;
        var shortcut = toggle == _settings.StartAtLogin ? UserShortcut.Login : UserShortcut.SendTo;
        toggle.IsEnabled = false;
        var enabled = toggle.IsOn;
        var write = SaveShortcutAsync();
        _saveShortcut = _saveShortcut.IsCompleted ? write : Task.WhenAll(_saveShortcut, write);
        await write;

        async Task SaveShortcutAsync()
        {
            try { await Task.Run(() => shortcut.SetEnabled(enabled)); }
            catch (Exception)
            {
                if (_closing) return;
                toggle.IsOn = !enabled;
                ViewModel.Error = "无法更改快捷方式，请检查目录权限或已有的同名快捷方式。";
            }
            finally
            {
                if (!_closing) toggle.IsEnabled = true;
            }
        }
    }

    internal void BringToFront()
    {
        if (_closing) return;
        if (!AppWindow.IsVisible) _placement.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    private void InitializeTray()
    {
        if (File.Exists(TrayPreference))
        {
            _tray = CreateTray();
            _settings.CloseToTray.IsOn = _tray != null;
            if (_tray == null) ViewModel.Error = TrayUnavailable;
        }
        _settings.CloseToTray.Toggled += CloseToTray_Toggled;
    }

    private TrayIcon? CreateTray()
    {
        var dispatcher = DispatcherQueue;
        return TrayIcon.Create(WinRT.Interop.WindowNative.GetWindowHandle(this),
            command => dispatcher.TryEnqueue(() => HandleTrayCommand(command)),
            () => new TrayMenuState(ViewModel.DeviceCards.Any(card => card.IsLocalRinging),
                CanOpenDropPanel ? IsDropPanelOpen : null, ViewModel.CanChangeLanState ? ViewModel.IsLanPaused : null));
    }

    private void HandleTrayCommand(TrayCommand command)
    {
        if (_closing || _tray == null) return;
        if (command == TrayCommand.StopLocalRing)
        {
            Views.LocalRingView.StopFromTray(ViewModel);
            return;
        }
        if (command == TrayCommand.Exit)
        {
            _ = ExitAsync();
            return;
        }
        if (command is TrayCommand.OpenDropPanel or TrayCommand.CloseDropPanel)
        {
            if (CanOpenDropPanel) _settings.DropPanel.IsOn = command == TrayCommand.OpenDropPanel;
            return;
        }
        if (command is TrayCommand.PauseLan or TrayCommand.ResumeLan)
        {
            _ = ChangeLanStateAsync(command == TrayCommand.PauseLan);
            return;
        }
        if (command == TrayCommand.ReceiveFolder && ViewModel.CanUseReceiveFolder)
        {
            _ = OpenDestinationAsync(ViewModel.Destination);
            return;
        }
        if (command == TrayCommand.SendFiles)
        {
            if (_recipientWindow != null) _recipientWindow.Activate();
            else if (_dialogGate.CurrentCount != 0) _ = SendFilesFromTrayAsync();
            else BringToFront();
            return;
        }

        BringToFront();
        if (command == TrayCommand.Unavailable)
        {
            _tray.Dispose();
            _tray = null;
            _settings.CloseToTray.IsOn = false;
            ViewModel.Error = TrayUnavailable;
            return;
        }
        if (_dialogGate.CurrentCount == 0) return;
        var target = command switch
        {
            TrayCommand.Devices => _devicesItem,
            TrayCommand.Transfer => _transferItem,
            TrayCommand.Cloud => _driveItem,
            TrayCommand.Settings => _settingsItem,
            _ => null
        };
        if (target == null) return;
        if (ReferenceEquals(_navigation.SelectedItem, target)) ShowPage(target);
        else _navigation.SelectedItem = target;
    }

    private async Task ChangeLanStateAsync(bool pause)
    {
        if (_closing || _dialogGate.CurrentCount == 0) return;
        var token = _lifetime.Token;
        var apply = ViewModel.PrepareLanChange(pause, token);
        if (apply == null) return;
        try
        {
            if (pause)
            {
                BringToFront();
                var dialog = new ContentDialog
                {
                    Title = "暂停局域网互联？",
                    Content = "将断开所有设备，结束投屏和相机预览，暂停剪贴板及通知同步，并取消正在进行的文件传输。登录状态、待发清单和传输记录会保留。",
                    PrimaryButtonText = "暂停",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowDialogAsync(dialog, token) != ContentDialogResult.Primary) return;
            }
            await apply();
            if (!_closing && !pause && ViewModel.IsLanPaused) BringToFront();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_closing) return;
            BringToFront();
            ViewModel.Error = "无法更改局域网互联状态，请重试。";
        }
    }

    private async void CloseToTray_Toggled(object sender, RoutedEventArgs args)
    {
        var toggle = _settings.CloseToTray;
        if (_closing || !toggle.IsEnabled || toggle.IsOn == (_tray != null)) return;
        toggle.IsEnabled = false;
        try
        {
            _saveTray = SetTrayAsync(toggle.IsOn);
            await _saveTray;
        }
        finally
        {
            if (!_closing)
            {
                toggle.IsOn = _tray != null;
                toggle.IsEnabled = true;
            }
        }
    }

    private async Task SetTrayAsync(bool enabled)
    {
        if (enabled)
        {
            _tray = CreateTray();
            if (_tray == null)
            {
                ViewModel.Error = TrayUnavailable;
                return;
            }
        }
        try
        {
            // 空标记只记录本机开关。关闭期间也要等待已经开始的写入。
            await Task.Run(() =>
            {
                if (enabled)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(TrayPreference)!);
                    using var marker = File.Open(TrayPreference, FileMode.OpenOrCreate, FileAccess.Write);
                }
                else File.Delete(TrayPreference);
            });
            if (!enabled && !_closing)
            {
                if (!AppWindow.IsVisible) BringToFront();
                _tray?.Dispose();
                _tray = null;
            }
        }
        catch (Exception)
        {
            if (_closing) return;
            BringToFront();
            if (enabled)
            {
                _tray?.Dispose();
                _tray = null;
            }
            ViewModel.Error = "无法保存托盘设置，请检查本机应用数据目录。";
        }
    }
}
