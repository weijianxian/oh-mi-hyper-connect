using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private RecipientWindow? _recipientWindow;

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
    internal async Task<bool> SendToDevicesAsync(string[] paths, CancellationToken token,
        Action<FileSelection>? selectionRead = null, bool preselect = true)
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
            return await ChooseRecipientsAsync(null, [.. paths], request.Token,
                selectionRead: selectionRead, preselect: preselect);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            ShowPendingFiles("无法发送，请检查文件权限和设备连接后重试。");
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
        TransferHistory.SendRequest? history = null, Action<FileSelection>? selectionRead = null, bool preselect = true)
    {
        if (_recipientWindow != null)
        {
            _recipientWindow.Activate();
            return false;
        }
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
        var title = failed != null ? "仅重试失败设备" : history != null ? "重新发送文件" : "选择接收设备";
        var devices = new StackPanel();
        var choices = new Dictionary<DeviceViewModel, CheckBox>();
        DeviceViewModel[] selected = [];
        IReadOnlyList<FileItem> files = [];
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? load = null;
        RecipientWindow? window = null;
        var names = DevicePicker.DuplicateNames(ViewModel);
        var preferred = ViewModel.DeviceChoices.Where(item => item.PreferredRecipient)
            .Select(item => item.StableId).ToHashSet(StringComparer.Ordinal);
        foreach (var device in candidates)
        {
            var id = device.Device.StableId;
            var name = names.GetValueOrDefault(id, device.DeviceName);
            var favorite = preferred.Contains(id);
            var description = favorite ? $"{name}，常用发送设备" : name;
            var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            // 常用设备只参与新建的桌面发送。已有目标的清单或重试仍按用户选定的范围预选。
            var selectedByDefault = failed != null || device == source ||
                paths != null && preselect && (favorite || preferred.Count == 0 && candidates.Length == 1);
            var choice = new CheckBox
            {
                Content = favorite ? Columns(8, [Auto, Star], Glyph("\uE735", 14).Centered(), label) : label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = device.Sender.CanEditFiles,
                IsChecked = device.Sender.CanEditFiles && selectedByDefault
            }.Tip(description).Named(description);
            choice.Click += (_, _) => BeginPreview();
            choices.Add(device, choice);
            devices.Children.Add(choice);
        }
        if (failed != null && failed.Count > candidates.Length)
            devices.Children.Add(Detail($"另有 {failed.Count - candidates.Length} 台失败设备未连接，可在连接后单独重试。"));

        var entered = false;
        ViewModel.PropertyChanged += DevicesChanged;
        foreach (var candidate in candidates) candidate.Sender.PropertyChanged += SenderChanged;
        if (history != null) ViewModel.SendHistory.Changed += HistoryChanged;
        try
        {
            await _dialogGate.WaitAsync(reading.Token);
            entered = true;
            reading.Token.ThrowIfCancellationRequested();
            window = _recipientWindow = new RecipientWindow();
            window.Closed += (_, _) =>
            {
                _recipientWindow = null;
                reading.Cancel();
            };
            if (paths is { Length: > 0 })
            {
                var summary = paths.Length == 1 ? paths[0] : $"{paths.Length} 项 · {Path.GetFileName(paths[0])}";
                window.ShowPreview(Stack(6, Detail(summary), Detail("选择接收设备后预览文件。")));
            }
            await window.ShowAsync(title, devices, BeginPreview, Confirm, reading.Token);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested) { return false; }
        finally
        {
            ViewModel.PropertyChanged -= DevicesChanged;
            foreach (var candidate in candidates) candidate.Sender.PropertyChanged -= SenderChanged;
            if (history != null) ViewModel.SendHistory.Changed -= HistoryChanged;
            try
            {
                reading.Cancel();
                if (load != null) await load;
            }
            finally
            {
                window = null;
                choices.Clear();
                if (entered) _dialogGate.Release();
            }
        }
        token.ThrowIfCancellationRequested();
        if (selected.Length == 0 || _closing || !ViewModel.IsSignedIn || ViewModel.IsChangingAccount) return false;
        if (history?.IsCurrent == false || (source != null && !SameConnection(source)) || !selected.All(SameConnection))
        {
            ViewModel.Error = "传输记录或设备连接已变化，请重新选择。";
            return false;
        }
        if ((source != null && !CanUseTarget(source)) || !selected.All(CanUseTarget)) return false;
        var owner = source ?? selected[0];
        return await owner.Sender.SendBatchAsync(files, selected.Select(device => device.Sender).ToArray(),
            fromQueue: source != null, token, history?.Retry, history == null ? null : () => history.IsCurrent);

        bool SameConnection(DeviceViewModel device)
        {
            if (!offered.TryGetValue(device, out var previous)) return false;
            return ViewModel.DeviceCards.Contains(device) && device.Device.Id == previous.Id &&
                device.Device.StableId == previous.StableId && device.Sender.Target is { } target &&
                target.Id == previous.Id && target.StableId == previous.StableId;
        }

        void HistoryChanged()
        {
            if (reading.IsCancellationRequested || history?.IsCurrent != false) return;
            if (!_closing && ViewModel.IsSignedIn && !ViewModel.IsChangingAccount)
                ViewModel.Error = "传输记录已变化，请重新选择。";
            reading.Cancel();
        }

        void BeginPreview()
        {
            if (window == null || reading.IsCancellationRequested) return;
            UpdateSelection();
            if (load != null || paths != null && !choices.Any(pair =>
                pair.Value.IsChecked == true && pair.Key.Sender.CanEditFiles && SameConnection(pair.Key))) return;
            window.ShowPreview(Inline(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 },
                Detail("正在读取文件…")));
            load = LoadPreviewAsync(window);
        }

        void SenderChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (reading.IsCancellationRequested || args.PropertyName != nameof(FileSendViewModel.CanEditFiles)) return;
            foreach (var (device, choice) in choices)
            {
                if (device.Sender == sender) choice.IsEnabled = device.Sender.CanEditFiles && SameConnection(device);
            }
            BeginPreview();
        }

        void UpdateSelection()
        {
            if (window == null || reading.IsCancellationRequested) return;
            var count = choices.Values.Count(choice => choice.IsChecked == true);
            window.UpdateSelection(count, count > 0 && files.Count > 0 && choices.All(pair =>
                pair.Value.IsChecked != true || pair.Key.Sender.CanEditFiles && SameConnection(pair.Key)));
        }

        void Confirm()
        {
            selected = choices.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray();
        }

        void DevicesChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (reading.IsCancellationRequested || args.PropertyName is not (nameof(ViewModel.DeviceCards)
                or nameof(ViewModel.IsSignedIn) or nameof(ViewModel.IsChangingAccount))) return;
            var removed = choices.Keys.Where(device => !SameConnection(device)).ToArray();
            if (!ViewModel.IsSignedIn || ViewModel.IsChangingAccount || removed.Length == choices.Count ||
                removed.Any(device => device == source || choices[device].IsChecked == true))
            {
                if (ViewModel.IsSignedIn && !ViewModel.IsChangingAccount)
                    ViewModel.Error = "设备已断开，请重新选择接收设备。";
                reading.Cancel();
                return;
            }
            // 断线后即使同一设备换地址上线，也要由用户重新选择新连接。
            foreach (var device in removed) choices[device].IsEnabled = false;
        }

        async Task LoadPreviewAsync(RecipientWindow target)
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
                    selectionRead?.Invoke(selection);
                    description = FileSelection.Describe(files) + selection.Skipped;
                }
                reading.Token.ThrowIfCancellationRequested();
                target.ShowPreview(SendPreview.Create(files, description, 240));
                UpdateSelection();
            }
            catch (Exception) when (reading.IsCancellationRequested) { }
            catch (FileSelectionException error)
            {
                files = [];
                var message = history == null ? error.Message : "源文件已变化或无法核对，请重新选择文件。";
                target.ShowPreview(Detail(message).Live());
            }
            catch (Exception error) when (history != null && error is InvalidDataException or
                IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
                System.Security.SecurityException)
            {
                files = [];
                target.ShowPreview(Detail(error is InvalidDataException
                    ? "文件已更改或无法核对，请打开接收文件夹重新选择。"
                    : "源文件已移动、被占用或无权读取，请检查后重试。").Live());
            }
        }
    }
}
