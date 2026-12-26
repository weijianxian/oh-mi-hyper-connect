using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.System;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow
{
    private readonly AppBarToggleButton _lockAspectRatio = new AppBarToggleButton
    {
        Label = "锁定画面比例", AllowFocusOnInteraction = false
    }.Named("锁定画面比例").Tip("在普通窗口中按手机画面比例调整大小");

    private void AddWindowCommands()
    {
        _lockAspectRatio.IsChecked = _placement.LockAspectRatio;
        _lockAspectRatio.Click += (_, _) => ApplyPlacement();
        var toolbar = _controls.Toolbar;
        toolbar.SecondaryCommands.Add(new AppBarSeparator());
        toolbar.SecondaryCommands.Add(_lockAspectRatio);
        var rightClick = new AppBarToggleButton
        {
            Label = "右键返回", AllowFocusOnInteraction = false, IsChecked = !_placement.NativeRightClick
        }.Named("右键返回").Tip("关闭后将右键点击和拖动发送到手机");
        _controls.RightClickBack = rightClick.IsChecked == true;
        rightClick.Click += (_, _) =>
        {
            _controls.RightClickBack = rightClick.IsChecked == true;
            SavePlacement(_placement with { NativeRightClick = !_controls.RightClickBack });
        };
        toolbar.SecondaryCommands.Add(rightClick);
    }

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closed) return;
        if (!FileWindowVisible) CancelFileSelection();
        if (args.DidPresenterChange) UpdatePresentation();
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
            QueuePlacement();
    }

    private void UpdatePresentation() =>
        _controls.ShowPresentation(IsFullScreen, (AppWindow.Presenter as OverlappedPresenter)?.IsAlwaysOnTop);

    private void ToggleFullScreen()
    {
        if (_closed) return;
        try
        {
            // Default 恢复原有的窗口呈现器及其置顶、最小尺寸等设置。
            if (!IsFullScreen) RememberPlacement();
            AppWindow.SetPresenter(IsFullScreen ? AppWindowPresenterKind.Default : AppWindowPresenterKind.FullScreen);
            UpdatePresentation();
        }
        catch (Exception)
        {
            Notify("无法切换全屏，请重试。", InfoBarSeverity.Error);
        }
    }

    private void TogglePin()
    {
        if (_closed || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        try
        {
            presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop;
            UpdatePresentation();
        }
        catch (Exception)
        {
            Notify("无法更改窗口置顶状态。", InfoBarSeverity.Error);
        }
    }

    private bool SendControlInput(ScreenInput input)
    {
        // 失焦或关闭时仍需让已捕获的指针发出抬起事件。
        if (input is not ScreenInput.Key) return _model.SendScreenInput(input);
        if (!_active || !FileWindowVisible || _dialogs.CurrentCount == 0 || !MatchesScreen(_model.Device))
            return false;
        if (_model.SendScreenInput(input)) return true;
        Notify("按键未发送，请稍后重试。", InfoBarSeverity.Warning);
        return false;
    }

    private bool CanHandleShortcut => _active && !_closed && _model.Screen == ScreenPhase.Playing &&
        !_controls.IsEditing && _dialogs.CurrentCount != 0 &&
        !ScreenIme.HasSystemModifier && !ScreenIme.Down(VirtualKey.Shift);

    // 只监听画面内的组合键，让工具栏保留方向键导航，电脑的媒体键仍调节本机音量。
    private void OnPhoneShortcut(object sender, KeyRoutedEventArgs args)
    {
        ScreenKey? key = args.Key switch
        {
            VirtualKey.Up => ScreenKey.VolumeUp,
            VirtualKey.Down => ScreenKey.VolumeDown,
            VirtualKey.P => ScreenKey.Power,
            _ => null
        };
        if (key == null || args.Handled || !ScreenIme.Down(VirtualKey.Control) || !CanHandleShortcut) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) _controls.SendKey(key.Value);
    }

    private async void OnShortcut(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !CanHandleShortcut) return;

        // 在画面的 TextBox 收到按键前处理本窗口命令。组合输入、手动编辑及弹层保留原生按键。
        var repeat = args.KeyStatus.WasKeyDown;
        args.Handled = true;
        switch (ScreenIme.Down(VirtualKey.Control), args.Key)
        {
            case (false, VirtualKey.F11):
            case (false, VirtualKey.Escape) when IsFullScreen:
                if (!repeat) ToggleFullScreen();
                break;
            case (true, VirtualKey.T) when _controls.Pin.IsEnabled:
                if (!repeat) TogglePin();
                break;
            case (true, VirtualKey.S):
                if (!repeat) await SaveFrameAsync();
                break;
            case (true, VirtualKey.M) when _controls.HasAudio:
                if (!repeat) _controls.ToggleMute();
                break;
            case (true, VirtualKey.I):
                if (!repeat) _controls.EditText();
                break;
            case (true, VirtualKey.R):
                if (!repeat) _controls.SendKey(ScreenKey.RecentApps);
                break;
            default:
                args.Handled = false;
                break;
        }
    }

    private async Task SaveFrameAsync()
    {
        if (_closed || _model.Screen != ScreenPhase.Playing || _dialogs.CurrentCount == 0 ||
            !_controls.Capture.IsEnabled || _player == null)
            return;
        _controls.SetSaving(true);
        var token = _lifetime.Token;
        var failure = "无法获取手机画面，请等画面稳定后重试。";
        try
        {
            using var bitmap = await _player.CaptureAsync(token);
            token.ThrowIfCancellationRequested();
            failure = "无法打开保存窗口，请重试。";
            var picker = new FileSavePicker(AppWindow.Id)
            {
                Title = "保存投屏画面",
                SuggestedFileName = $"投屏_{DateTime.Now:yyyyMMdd_HHmmss}",
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                DefaultFileExtension = ".png",
                ShowOverwritePrompt = true
            };
            picker.FileTypeChoices.Add("PNG 图片", [".png"]);
            var file = await ShowDialogAsync(() => picker.PickSaveFileAsync().AsTask(token), token);
            if (file == null) return;
            var path = file.Path;
            failure = "保存画面失败，请检查目录权限和可用空间。";
            await Task.Run(() => ScreenCapture.SaveAsync(bitmap, path, token), token);
            Notify($"已保存 {Path.GetFileName(path)}", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException)
        {
            Notify("请使用 .png 文件扩展名。", InfoBarSeverity.Warning);
        }
        catch (Exception)
        {
            Notify(failure, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_closed) _controls.SetSaving(false);
        }
    }
}
