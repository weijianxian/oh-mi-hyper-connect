using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow
{
    private readonly SemaphoreSlim _dialogs = new(1, 1);
    private readonly AppBarButton _cancelReading = FileButton("\uE711", "取消读取");
    private CancellationTokenSource? _fileRequest;
    private bool _submitted;

    private bool FileWindowVisible => !_closed && AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    // 同一台手机重新上线时可能复用发送清单。旧投屏窗口只接受最初认证的连接。
    private bool MatchesScreen(TransferDevice? device) =>
        device != null && device.Id == _screenDevice.Id && device.StableId == _screenDevice.StableId;

    private DeviceViewModel? FileTarget() =>
        FileWindowVisible && _model.Screen == ScreenPhase.Playing && MatchesScreen(_model.Device) &&
        MatchesScreen(_model.Sender.Target) ? _model : null;

    private static AppBarButton FileButton(string glyph, string label) => new AppBarButton
    {
        Label = label, Icon = Glyph(glyph, 16), AllowFocusOnInteraction = false
    }.Named(label).Tip(label);

    private void AddFileCommands()
    {
        var files = FileButton("\uE898", "发送文件");
        files.DynamicOverflowOrder = _controls.Capture.DynamicOverflowOrder;
        files.Click += async (_, _) => await SendFilesAsync();
        var commands = _controls.Toolbar.PrimaryCommands;
        commands.Insert(commands.IndexOf(_controls.Capture), files);
        var folder = FileButton("\uE8B7", "发送文件夹");
        folder.Click += async (_, _) => await SendFilesAsync(folder: true);
        _controls.Toolbar.SecondaryCommands.Add(folder);
        _cancelReading.Visibility = Visibility.Collapsed;
        _cancelReading.Click += (_, _) =>
        {
            if (_submitted || _fileRequest == null) return;
            CancelFileSelection();
            Notify("已取消读取。", InfoBarSeverity.Informational);
        };
        _controls.Toolbar.SecondaryCommands.Add(_cancelReading);
    }

    private async void OnFilesDropped(DeviceViewModel device, DragEventArgs args)
    {
        if (device == _model) await SendFilesAsync(args);
    }

    private void CancelFileSelection()
    {
        // 传输会话沿用同一个令牌。提交后由传输会话管理取消。
        if (!_submitted) _fileRequest?.Cancel();
    }

    private async Task SendFilesAsync(DragEventArgs? drop = null, bool folder = false)
    {
        if (!FileWindowVisible) return;
        if (FileTarget() == null)
        {
            Notify("投屏设备已断开，请重新连接。", InfoBarSeverity.Warning);
            return;
        }
        if (_fileRequest != null || !_model.Sender.CanEditFiles)
        {
            Notify("设备正在处理其他文件，请稍后重试。", InfoBarSeverity.Informational);
            return;
        }

        using var request = new CancellationTokenSource();
        _fileRequest = request;
        var cancelled = false;
        const string prepareFailure = "无法准备文件，请检查选择和访问权限。";
        var failure = drop == null ? "无法选择文件，请重试。" : "无法读取拖放的文件，请用文件选择器重试。";
        try
        {
            var result = await _model.Sender.SelectFilesAsync(ReadPathsAsync, true, PreviewAsync, request.Token, Submitted);
            if (!FileWindowVisible || request.IsCancellationRequested || cancelled) return;
            if (FileTarget() == null) Notify("投屏设备已断开，请重新连接。", InfoBarSeverity.Warning);
            else if (result != null) ShowSendResult(result);
            else Notify(failure, InfoBarSeverity.Error);
        }
        catch (OperationCanceledException)
        {
            if (FileWindowVisible && FileTarget() == null) Notify("投屏设备已断开，请重新连接。", InfoBarSeverity.Warning);
        }
        catch (Exception)
        {
            if (FileWindowVisible && !request.IsCancellationRequested) Notify(failure, InfoBarSeverity.Error);
        }
        finally
        {
            _fileRequest = null;
            _submitted = false;
            if (!_closed) _cancelReading.Visibility = Visibility.Collapsed;
        }

        async Task<string[]> ReadPathsAsync(CancellationToken token)
        {
            var paths = drop != null
                ? await FileDropTarget.ReadPathsAsync(drop, token)
                : await ShowDialogAsync(() => SendPreview.PickPathsAsync(
                    AppWindow.Id, _model.DeviceName, folder, sendImmediately: true, token), token);
            drop = null;
            token.ThrowIfCancellationRequested();
            cancelled = paths.Length == 0;
            if (cancelled || FileTarget() == null) return [];
            failure = prepareFailure;
            _cancelReading.Visibility = Visibility.Visible;
            return paths;
        }

        async Task<bool> PreviewAsync(FileSelection batch, CancellationToken token)
        {
            if (FileTarget() == null) return false;
            failure = "无法预览文件，请重新选择。";
            var confirmed = await ShowDialogAsync(() => ConfirmFilesAsync(batch, token), token);
            cancelled = !confirmed;
            failure = prepareFailure;
            return confirmed && FileTarget() != null;
        }

        void Submitted()
        {
            _submitted = true;
            failure = "发送失败，请查看传输记录。";
            if (FileTarget() == null) return;
            _cancelReading.Visibility = Visibility.Collapsed;
            Notify("正在发送，可在「文件互传」查看进度。", InfoBarSeverity.Informational);
        }
    }

    private void ShowSendResult(TransferSnapshot result)
    {
        var (message, severity) = result.Progress.Phase switch
        {
            TransferPhase.Completed => ($"已发送 {result.Files.Count} 个文件。", InfoBarSeverity.Success),
            TransferPhase.Declined => ("对方已拒绝接收。", InfoBarSeverity.Warning),
            TransferPhase.Cancelled => (result.Error ?? "已取消发送。", InfoBarSeverity.Informational),
            _ => (result.Error ?? "发送失败，请查看传输记录。", InfoBarSeverity.Error)
        };
        Notify(message, severity);
    }

    private async Task<bool> ConfirmFilesAsync(FileSelection batch, CancellationToken token)
    {
        var dialog = SendPreview.Confirmation(_model.DeviceName, batch);
        dialog.XamlRoot = Content.XamlRoot;
        dialog.RequestedTheme = ElementTheme.Dark;
        var dispatcher = DispatcherQueue;
        using var cancellation = token.Register(() => dispatcher.TryEnqueue(() =>
        {
            if (!_closed && dialog.IsLoaded) dialog.Hide();
        }));
        var result = await dialog.ShowAsync().AsTask(token);
        token.ThrowIfCancellationRequested();
        return result == ContentDialogResult.Primary;
    }

    private async Task<T> ShowDialogAsync<T>(Func<Task<T>> show, CancellationToken token)
    {
        // 截图保存、发送选择器和目录确认共用本投屏窗口的弹层，其他投屏窗口各自独立。
        await _dialogs.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            return await show();
        }
        finally
        {
            _dialogs.Release();
        }
    }
}
