using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.ApplicationModel.DataTransfer;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private DropPanelWindow? _dropPanel;
    private IReadOnlyList<DeviceViewModel> _dropPanelDevices = [];
    private CancellationTokenSource? _dropPanelRead;
    private Task _dropPanelSelection = Task.CompletedTask;
    private Task _dropPanelSend = Task.CompletedTask;
    private long _pendingEnabledCallback;

    private bool CanOpenDropPanel => !_closing && ViewModel.IsSignedIn && !ViewModel.IsChangingAccount;
    private bool IsDropPanelOpen => _dropPanel != null;

    private void InitializeDropPanel()
    {
        _settings.DropPanel.IsEnabled = CanOpenDropPanel;
        _settings.DropPanel.Toggled += DropPanelToggled;
        ViewModel.PropertyChanged += DropPanelSourceChanged;
        _pendingEnabledCallback = _pendingCard.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
            (_, _) => UpdateDropPanel());
    }

    private void DropPanelToggled(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleSwitch toggle) return;
        if (!toggle.IsOn || !CanOpenDropPanel)
        {
            _dropPanel?.Close();
            toggle.IsOn = false;
            return;
        }
        if (_dropPanel != null) return;
        try
        {
            _dropPanel = new DropPanelWindow(CanAcceptDrop, SelectFromDropPanel);
            _dropPanel.Closed += DropPanelClosed;
            BindDropPanelDevices();
            _dropPanel.Start();
        }
        catch (Exception)
        {
            _dropPanel?.Close();
            toggle.IsOn = false;
            if (_closing) return;
            BringToFront();
            ViewModel.Error = "无法打开拖放浮窗，请重试。";
        }
    }

    private void DropPanelSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.IsSignedIn) or nameof(ViewModel.IsChangingAccount))
        {
            _settings.DropPanel.IsEnabled = CanOpenDropPanel;
            if (!CanOpenDropPanel) _dropPanel?.Close();
        }
        if (args.PropertyName == nameof(ViewModel.DeviceCards) && _dropPanel != null)
            BindDropPanelDevices();
        if (args.PropertyName == nameof(ViewModel.LanStatus)) UpdateDropPanel();
    }

    private void BindDropPanelDevices()
    {
        foreach (var device in _dropPanelDevices) device.Sender.PropertyChanged -= DropPanelSenderChanged;
        _dropPanelDevices = _dropPanel == null ? [] : ViewModel.DeviceCards;
        foreach (var device in _dropPanelDevices) device.Sender.PropertyChanged += DropPanelSenderChanged;
        UpdateDropPanel();
    }

    private void DropPanelSenderChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(FileSendViewModel.CanEditFiles)) UpdateDropPanel();
    }

    private void UpdateDropPanel() =>
        _dropPanel?.Update(_dropPanelRead != null ? "正在读取…" : DropPanelUnavailable());

    private bool CanAcceptDrop() =>
        _dropPanelRead == null && _dialogGate.CurrentCount != 0 && DropPanelUnavailable() == null;

    private string? DropPanelUnavailable()
    {
        if (ViewModel.IsLanPaused) return "互联已暂停";
        if (!_pendingCard.IsEnabled) return "正在处理文件";
        if (!CanOpenDropPanel || ViewModel.DeviceCards.Count == 0) return "等待设备连接";
        return ViewModel.DeviceCards.Any(card => card.Sender.CanEditFiles &&
            card.Device.IsSameConnection(card.Sender.Target)) ? null : "设备正忙";
    }

    private Task SelectFromDropPanel(DragEventArgs drop)
    {
        if (_dropPanel is not { IsOpen: true } panel || !CanAcceptDrop()) return Task.CompletedTask;
        return _dropPanelSelection = ReadDropPanelFilesAsync(panel, drop);
    }

    private async Task ReadDropPanelFilesAsync(DropPanelWindow panel, DragEventArgs drop)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _dropPanelRead = read;
        UpdateDropPanel();
        try
        {
            var paths = await QueueDropPanelFilesAsync(panel, drop, read.Token);
            if (paths.Length == 0 || read.IsCancellationRequested || _dropPanel != panel || !CanOpenDropPanel) return;
            // 释放系统拖放延迟对象后再打开独立预览。已提交的传输归属互传会话。
            _dropPanelSend = SendPendingSelectionAsync(paths);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!read.IsCancellationRequested && _dropPanel == panel)
                ShowPendingFiles(error is FileSelectionException ? error.Message : "无法读取文件，请检查访问权限后重试。");
        }
        finally
        {
            _dropPanelRead = null;
            UpdateDropPanel();
        }
    }

    private async Task<string[]> QueueDropPanelFilesAsync(DropPanelWindow panel, DragEventArgs drop,
        CancellationToken token)
    {
        var deferral = drop.GetDeferral();
        try
        {
            var paths = await FileDropTarget.StoragePathsAsync(drop.DataView, token);
            if (token.IsCancellationRequested || _dropPanel != panel || !CanOpenDropPanel) return [];
            if (paths.Length == 0) throw new FileSelectionException("没有读到文件，请重新选择。");
            if (DropPanelUnavailable() != null || _dialogGate.CurrentCount == 0)
                throw new FileSelectionException("设备或窗口状态已变化，请重新选择。");
            if (paths.Length > DesktopLaunch.MaxPaths ||
                paths.Sum(path => (long)path.Length) > DesktopLaunch.MaxPathCharacters)
                throw new FileSelectionException(DesktopLaunch.TooManyPaths);
            if (paths.Any(path => !DesktopLaunch.IsSelectionPath(path)))
                throw new FileSelectionException("请选择可在本机访问的文件或文件夹。");
            if (!QueueExplorerFiles(paths)) throw new FileSelectionException(ViewModel.Error ?? "请重新选择文件。");
            drop.AcceptedOperation = DataPackageOperation.Copy;
            return paths;
        }
        finally { deferral.Complete(); }
    }

    private void DropPanelClosed(object sender, WindowEventArgs args)
    {
        if (_dropPanel is not { } panel || !ReferenceEquals(panel, sender)) return;
        panel.Closed -= DropPanelClosed;
        _dropPanel = null;
        _dropPanelRead?.Cancel();
        BindDropPanelDevices();
        _settings.DropPanel.IsOn = false;
    }

    private Task CloseDropPanelAsync()
    {
        ViewModel.PropertyChanged -= DropPanelSourceChanged;
        _settings.DropPanel.Toggled -= DropPanelToggled;
        _pendingCard.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, _pendingEnabledCallback);
        _dropPanel?.Close();
        return Task.WhenAll(_dropPanelSelection, _dropPanelSend);
    }
}
