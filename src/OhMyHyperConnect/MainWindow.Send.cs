using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private async Task<string[]> PickSendPathsAsync(DeviceViewModel device, bool folder,
        bool sendImmediately, CancellationToken token)
    {
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            return await SendPreview.PickPathsAsync(AppWindow.Id, device.DeviceName, folder, sendImmediately, token);
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private static async Task<string[]> PasteFilePathsAsync(CancellationToken token)
    {
        // 只响应当前设备行的显式粘贴，且只取资源管理器提供的存储项。
        var data = Clipboard.GetContent();
        if (data.Contains("ExcludeClipboardContentFromMonitorProcessing") || data.Contains("Clipboard Viewer Ignore") ||
            !await AllowsSharingAsync("CanUploadToCloudClipboard") ||
            !await AllowsSharingAsync("CanIncludeInClipboardHistory"))
            throw new FileSelectionException("剪贴板内容已限制共享，请用文件选择器添加。");
        var paths = await FileDropTarget.StoragePathsAsync(data, token);
        if (paths.Length == 0) throw new FileSelectionException("请先在资源管理器中复制文件或文件夹。");
        return paths;

        async Task<bool> AllowsSharingAsync(string format)
        {
            if (!data.Contains(format)) return true;
            var value = await data.GetDataAsync(format).AsTask(token);
            if (value is not IBuffer { Length: 4 } buffer) return value is 1 or 1u;
            using var reader = DataReader.FromBuffer(buffer);
            return reader.ReadUInt32() == 1;
        }
    }

    private async Task<bool> PreviewSendAsync(DeviceViewModel device, FileSelection selection, CancellationToken token)
    {
        var dialog = SendPreview.Confirmation(device.DeviceName, selection);
        return await ShowDialogAsync(dialog, token) == ContentDialogResult.Primary;
    }

    /// <summary>资源管理器选择直接进入预览。仅所有选中设备都已确认完成时返回 true。</summary>
    internal async Task<bool> SendToDevicesAsync(string[] paths, CancellationToken token)
    {
        if (_closing || paths.Length == 0 || token.IsCancellationRequested) return false;
        if (paths.Length > FileSelection.MaxEntries)
        {
            ViewModel.Error = FileSelection.TooManyEntries().Message;
            return false;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        try
        {
            return await ChooseRecipientsAsync(null, [.. paths], request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            if (!_closing) ViewModel.Error = "无法发送，请检查文件权限和设备连接后重试。";
            return false;
        }
    }

    private async Task SendFromHistoryAsync(TransferHistory.SendRequest request)
    {
        if (_closing || !request.IsCurrent) return;
        try
        {
            await ChooseRecipientsAsync(null, null, _lifetime.Token, request);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception)
        {
            if (!_closing && request.IsCurrent) ViewModel.Error = "无法重新发送，请检查文件权限和设备连接。";
        }
    }

    private async Task<bool> ChooseRecipientsAsync(DeviceViewModel? source, string[]? paths, CancellationToken token,
        TransferHistory.SendRequest? history = null)
    {
        var failed = history?.FailedTargets;
        var candidates = ViewModel.DeviceCards.Where(device => failed == null ||
            failed.ContainsKey(device.Device.StableId)).ToArray();
        if (!ViewModel.IsSignedIn || ViewModel.IsChangingAccount || candidates.Length == 0)
        {
            ViewModel.Error = failed == null ? "请先连接同一小米账号下的设备。" : "发送失败的设备尚未连接，请连接后重试。";
            return false;
        }
        if (history != null && candidates.All(device => !device.Sender.CanEditFiles))
        {
            ViewModel.Error = "接收设备正在处理其他文件，请稍后重试。";
            return false;
        }
        var offered = candidates.ToDictionary(device => device, device => device.Device);
        var preview = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = Inline(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 },
                Detail("正在读取文件…"))
        };
        var devices = new StackPanel();
        var choices = new Dictionary<DeviceViewModel, CheckBox>();
        var dialog = new ContentDialog
        {
            Title = failed != null ? "仅重试失败设备" : history != null ? "重新发送文件" : "选择接收设备",
            PrimaryButtonText = "发送",
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = Stack(12, preview, new ScrollViewer
            {
                Content = devices, MaxHeight = 156, HorizontalContentAlignment = HorizontalAlignment.Stretch
            }.Named("接收设备"))
        };
        IReadOnlyList<FileItem> files = [];
        foreach (var device in candidates)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = device.DeviceName, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsChecked = device.Sender.CanEditFiles && (failed != null || device == source ||
                    (history == null && source == null && candidates.Length == 1))
            }.Tip(device.DeviceName).Named(device.DeviceName)
                .Bind(Control.IsEnabledProperty, device.Sender, nameof(device.Sender.CanEditFiles));
            choice.Click += (_, _) => UpdateSelection();
            choices.Add(device, choice);
            devices.Children.Add(choice);
        }
        if (failed != null && failed.Count > candidates.Length)
            devices.Children.Add(Detail($"另有 {failed.Count - candidates.Length} 台失败设备未连接，可在连接后单独重试。"));

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        ViewModel.PropertyChanged += DevicesChanged;
        if (history != null) ViewModel.SendHistory.Changed += HistoryChanged;
        var load = LoadPreviewAsync();
        try
        {
            if (await ShowDialogAsync(dialog, reading.Token) != ContentDialogResult.Primary) return false;
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { return false; }
        finally
        {
            ViewModel.PropertyChanged -= DevicesChanged;
            if (history != null) ViewModel.SendHistory.Changed -= HistoryChanged;
            reading.Cancel();
            await load;
        }
        token.ThrowIfCancellationRequested();
        var selected = choices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray();
        if (history?.IsCurrent == false || !selected.All(SameConnection))
        {
            if (ViewModel.IsSignedIn) ViewModel.Error = "传输记录或设备连接已变化，请重新选择。";
            return false;
        }
        if (selected.Length == 0 || (source != null && !CanUseTarget(source)) || !selected.All(CanUseTarget))
            return false;
        var owner = source ?? selected[0];
        return await owner.Sender.SendBatchAsync(files, selected.Select(device => device.Sender).ToArray(),
            fromQueue: source != null, token, history?.Retry, history == null ? null : () => history.IsCurrent);

        bool SameConnection(DeviceViewModel device)
        {
            var previous = offered[device];
            return ViewModel.DeviceCards.Contains(device) && device.Device.Id == previous.Id &&
                device.Device.StableId == previous.StableId && device.Sender.Target is { } target &&
                target.Id == previous.Id && target.StableId == previous.StableId;
        }

        void HistoryChanged()
        {
            if (history?.IsCurrent != false) return;
            if (!_closing && ViewModel.IsSignedIn && !ViewModel.IsChangingAccount)
                ViewModel.Error = "传输记录已变化，请重新选择。";
            reading.Cancel();
        }

        void UpdateSelection()
        {
            var count = choices.Values.Count(choice => choice.IsChecked == true);
            dialog.PrimaryButtonText = count > 0 ? $"发送到 {count} 台设备" : "发送";
            dialog.IsPrimaryButtonEnabled = count > 0 && files.Count > 0;
        }

        void DevicesChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is not (nameof(ViewModel.DeviceCards) or nameof(ViewModel.IsSignedIn)
                or nameof(ViewModel.IsChangingAccount))) return;
            var removed = choices.Keys.Where(device => !SameConnection(device)).ToArray();
            if (!ViewModel.IsSignedIn || ViewModel.IsChangingAccount || removed.Length == choices.Count ||
                removed.Any(device => device == source || choices[device].IsChecked == true))
            {
                if (ViewModel.IsSignedIn && !ViewModel.IsChangingAccount) ViewModel.Error = "设备已断开，请重新选择接收设备。";
                reading.Cancel();
                return;
            }
            // 断线后即使同一设备换地址上线，也要由用户重新选择新连接。
            foreach (var device in removed) choices[device].IsEnabled = false;
        }

        async Task LoadPreviewAsync()
        {
            try
            {
                string description;
                if (history != null)
                {
                    files = await history.ReadFilesAsync(reading.Token);
                    reading.Token.ThrowIfCancellationRequested();
                    description = FileSelection.Describe(files);
                }
                else if (source != null)
                {
                    files = source.Sender.Files.ToArray();
                    description = source.Sender.Notice;
                }
                else
                {
                    var selection = await Task.Run(() =>
                        FileSelection.Read(paths!, [], null, reading.Token), reading.Token);
                    reading.Token.ThrowIfCancellationRequested();
                    files = selection.Files;
                    description = FileSelection.Describe(files) + selection.Skipped;
                }
                preview.Content = SendPreview.Create(files, description, 168);
                UpdateSelection();
            }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
            catch (FileSelectionException error)
            {
                files = [];
                preview.Content = Detail(history == null ? error.Message : "源文件已变化或无法核对，请重新选择文件。").Live();
            }
            catch (Exception error) when (history != null && error is InvalidDataException or
                IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
                System.Security.SecurityException)
            {
                files = [];
                preview.Content = Detail(error is InvalidDataException
                    ? "文件已更改或无法核对，请打开接收文件夹重新选择。"
                    : "源文件已移动、被占用或无权读取，请检查后重试。").Live();
            }
        }
    }
}
