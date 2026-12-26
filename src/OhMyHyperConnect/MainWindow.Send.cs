using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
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
            if (folder)
            {
                var picker = new FolderPicker(AppWindow.Id)
                {
                    Title = $"选择要发送到 {device.DeviceName} 的文件夹",
                    CommitButtonText = sendImmediately ? "预览文件" : "添加文件夹"
                };
                var result = await picker.PickSingleFolderAsync().AsTask(token);
                return result == null ? [] : [result.Path];
            }

            var files = new FileOpenPicker(AppWindow.Id)
            {
                Title = $"发送到 {device.DeviceName}",
                CommitButtonText = sendImmediately ? "发送" : "添加"
            };
            var results = await files.PickMultipleFilesAsync().AsTask(token);
            if (results == null) return [];
            if (results.Count > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
            return results.Select(file => file.Path).ToArray();
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private static async Task<string[]> StoragePathsAsync(DataPackageView data, CancellationToken token)
    {
        if (!data.Contains(StandardDataFormats.StorageItems)) return [];
        var items = await data.GetStorageItemsAsync().AsTask(token);
        if (items.Count > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
        var paths = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            paths[i] = item.IsOfType(StorageItemTypes.File) || item.IsOfType(StorageItemTypes.Folder)
                ? item.Path : string.Empty;
        }
        return paths;
    }

    private static async Task<string[]> PasteFilePathsAsync(CancellationToken token)
    {
        // 只响应当前设备行的显式粘贴，且只取资源管理器提供的存储项。
        var data = Clipboard.GetContent();
        if (data.Contains("ExcludeClipboardContentFromMonitorProcessing") || data.Contains("Clipboard Viewer Ignore") ||
            !await AllowsSharingAsync("CanUploadToCloudClipboard") ||
            !await AllowsSharingAsync("CanIncludeInClipboardHistory"))
            throw new FileSelectionException("剪贴板内容已限制共享，请用文件选择器添加。");
        var paths = await StoragePathsAsync(data, token);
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
        var dialog = new ContentDialog
        {
            Title = new TextBlock
            {
                Text = $"发送到 {device.DeviceName}？", TextWrapping = TextWrapping.Wrap,
                MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
            }.Tip(device.DeviceName),
            Content = SendPreview(selection.Files, FileSelection.Describe(selection.Files) + selection.Skipped, 240),
            PrimaryButtonText = "发送",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowDialogAsync(dialog, token) == ContentDialogResult.Primary;
    }

    private static StackPanel SendPreview(IReadOnlyList<FileItem> files, string description, double maxHeight)
    {
        var preview = Stack(6, Heading(FileItem.Summary(files)));
        if (description.Length > 0) preview.Children.Add(Detail(description));
        var items = files.Select(file => file.CanRemove
            ? new FileItem(new TransferFile(file.FileName, file.Size), file.Path) : file).ToArray();
        preview.Children.Add(ItemList.Files(items, "本次发送的文件", maxHeight));
        return preview;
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

    private async Task<bool> ChooseRecipientsAsync(DeviceViewModel? source, string[]? paths, CancellationToken token)
    {
        if (!ViewModel.IsSignedIn || ViewModel.DeviceCards.Count == 0)
        {
            ViewModel.Error = "请先连接同一小米账号下的设备。";
            return false;
        }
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
            Title = "选择接收设备",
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
        foreach (var device in ViewModel.DeviceCards)
        {
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = device.DeviceName, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsChecked = device.Sender.CanEditFiles &&
                    (device == source || (source == null && ViewModel.DeviceCards.Count == 1))
            }.Tip(device.DeviceName).Named(device.DeviceName)
                .Bind(Control.IsEnabledProperty, device.Sender, nameof(device.Sender.CanEditFiles));
            choice.Click += (_, _) => UpdateSelection();
            choices.Add(device, choice);
            devices.Children.Add(choice);
        }

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        ViewModel.PropertyChanged += DevicesChanged;
        var load = LoadPreviewAsync();
        try
        {
            if (await ShowDialogAsync(dialog, reading.Token) != ContentDialogResult.Primary) return false;
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { return false; }
        finally
        {
            ViewModel.PropertyChanged -= DevicesChanged;
            reading.Cancel();
            await load;
        }
        token.ThrowIfCancellationRequested();
        var selected = choices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray();
        if (selected.Length == 0 || (source != null && !CanUseTarget(source)) || !selected.All(CanUseTarget))
            return false;
        var owner = source ?? selected[0];
        return await owner.Sender.SendBatchAsync(files, selected.Select(device => device.Sender).ToArray(),
            fromQueue: source != null, token);

        void UpdateSelection()
        {
            var count = choices.Values.Count(choice => choice.IsChecked == true);
            dialog.PrimaryButtonText = count > 0 ? $"发送到 {count} 台设备" : "发送";
            dialog.IsPrimaryButtonEnabled = count > 0 && files.Count > 0;
        }

        void DevicesChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is not (nameof(ViewModel.DeviceCards) or nameof(ViewModel.IsSignedIn))) return;
            var removed = choices.Keys.Where(device => !ViewModel.DeviceCards.Contains(device)).ToArray();
            if (!ViewModel.IsSignedIn || removed.Length == choices.Count ||
                removed.Any(device => device == source || choices[device].IsChecked == true))
            {
                if (ViewModel.IsSignedIn) ViewModel.Error = "设备已断开，请重新选择接收设备。";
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
                if (source != null)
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
                preview.Content = SendPreview(files, description, 168);
                UpdateSelection();
            }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
            catch (FileSelectionException error)
            {
                preview.Content = Detail(error.Message).Live();
            }
        }
    }
}
