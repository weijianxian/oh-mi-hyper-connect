using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private sealed class PendingPath(string path)
    {
        internal string Path { get; } = path;
        internal bool Selected { get; set; } = true;
        internal string? Reason { get; set; }
        internal bool PartiallyProcessed { get; set; }
    }

    private readonly List<PendingPath> _pendingPaths = [];
    private readonly ContentControl _pendingCard = new()
    {
        Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _pendingSummary = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _pendingNotice = Detail().Live();
    private readonly SplitButton _pendingSend = new() { Content = "选择设备" };
    private readonly Flyout _pendingDetails = new();

    private ContentControl ExplorerSelection()
    {
        _pendingDetails.Opening += (_, _) => _pendingDetails.Content = PendingList();
        _pendingDetails.Closed += (_, _) => _pendingDetails.Content = null;
        var selected = new Button
        {
            Style = Style("SubtleButtonStyle"), Content = _pendingSummary, Flyout = _pendingDetails,
            HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch
        }.Tip("查看并勾选文件和文件夹");

        var devices = new MenuFlyout();
        devices.Opening += (_, _) =>
        {
            devices.Items.Clear();
            var names = DevicePicker.DuplicateNames(ViewModel);
            foreach (var device in ViewModel.DeviceCards)
            {
                var id = device.Device.StableId;
                var name = names.GetValueOrDefault(id, device.DeviceName);
                var item = new MenuFlyoutItem
                {
                    Text = $"添加到 {name} 的待发列表", IsEnabled = device.Sender.CanEditFiles, Tag = device,
                    Icon = ViewModel.IsPreferredRecipient(id) ? Glyph("\uE735", 14) : null
                };
                item.Click += AddExplorerFiles_Click;
                devices.Items.Add(item);
            }
        };
        _pendingSend.Flyout = devices;
        _pendingSend.Named("预览并选择接收设备");
        _pendingSend.Click += async (_, _) => await SendPendingSelectionAsync(CheckedPaths());
        var clear = new Button { Content = Glyph("\uE711", 14), Style = Style("SubtleButtonStyle") }
            .Named("清空候选清单").Tip("清空候选清单")
            .OnClick((_, _) => ClearExplorerSelection());
        _pendingCard.Content = Card(Stack(4, Columns(6, [Star, Auto, Auto], selected, _pendingSend, clear),
            _pendingNotice));
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.IsSignedIn) && !ViewModel.IsSignedIn)
                ClearExplorerSelection();
            else if (args.PropertyName is nameof(ViewModel.HasDevices) or nameof(ViewModel.IsChangingAccount)
                or nameof(ViewModel.IsSignedIn))
                UpdateExplorerSelection();
        };
        return _pendingCard;
    }

    private ListView PendingList()
    {
        var list = ItemList.Create(_pendingPaths.ToArray(), "待选文件和文件夹", Row, 260);
        list.MaxWidth = 360;
        return list;

        CheckBox Row(PendingPath item)
        {
            var content = Stack(2, new TextBlock
            {
                Text = item.Path, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (item.Reason != null) content.Children.Add(Detail(item.Reason));
            var check = new CheckBox
            {
                Content = content, IsChecked = item.Selected, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            }.Named(item.Reason == null ? item.Path : $"{item.Path}，{item.Reason}").Tip(item.Path);
            check.Click += (_, _) =>
            {
                item.Selected = check.IsChecked == true;
                UpdateExplorerSelection();
            };
            return check;
        }
    }

    private string[] CheckedPaths() => _pendingPaths.Where(item => item.Selected).Select(item => item.Path).ToArray();

    private void ShowPendingFiles(string? message = null)
    {
        if (_closing) return;
        BringToFront();
        if (!ReferenceEquals(_navigation.SelectedItem, _transferItem)) _navigation.SelectedItem = _transferItem;
        else if (_history.Visibility == Visibility.Visible) ShowPage(_transferItem);
        if (message != null) ViewModel.Error = message;
    }

    private Task ShowExplorerSelectionAsync(string[] paths, string? message) =>
        PreviewDesktopFilesAsync(paths, message, fromLaunch: false);

    private async Task PreviewDesktopFilesAsync(string[] paths, string? message, bool fromLaunch)
    {
        if (_closing) return;
        if (message != null)
        {
            ShowPendingFiles(message);
            return;
        }
        if (!QueueExplorerFiles(paths))
        {
            ShowPendingFiles(ViewModel.Error);
            return;
        }
        if (_recipientWindow != null)
        {
            // 新到的候选保留在清单中，本次确认只针对窗口打开时的选择。
            _recipientWindow.Activate();
            return;
        }
        if (_dialogGate.CurrentCount == 0 || !_pendingCard.IsEnabled || ViewModel.IsChangingAccount ||
            !ViewModel.IsSignedIn || !ViewModel.HasDevices)
        {
            ShowPendingFiles();
            return;
        }
        // 命令行参数只能成为候选项，用户在独立窗口亲自勾选设备后才允许读取路径。
        await SendPendingSelectionAsync(paths, preselect: !fromLaunch);
    }

    private async Task SendPendingSelectionAsync(string[] selection, DeviceViewModel? device = null, bool preselect = true)
    {
        if (_closing || !_pendingCard.IsEnabled || selection.Length == 0 || ViewModel.IsChangingAccount) return;
        // 保留本次明确选择的顺序和行对象。等待预览或传输期间，资源管理器仍可追加其他候选。
        var available = _pendingPaths.Where(item => item.Selected)
            .ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var snapshot = selection.Distinct(StringComparer.OrdinalIgnoreCase).Where(available.ContainsKey)
            .Select(path => available[path]).ToArray();
        if (snapshot.Length == 0)
        {
            ShowPendingFiles("文件夹已处理过部分文件。请在清单里重新勾选，或单独选择遗漏的文件。");
            return;
        }
        var paths = snapshot.Select(item => item.Path).ToArray();
        var generation = ViewModel.SendHistory.Generation;
        FileSelection? batch = null;
        _pendingDetails.Hide();
        _pendingCard.IsEnabled = false;
        try
        {
            if (device == null)
            {
                if (!await SendToDevicesAsync(paths, _lifetime.Token, result => batch = result, preselect)) return;
            }
            else
            {
                await device.Sender.SelectFilesAsync(_ => Task.FromResult(paths), sendImmediately: false,
                    preview: null, _lifetime.Token, queued: result => batch = result);
            }
            if (batch == null || _closing || generation != ViewModel.SendHistory.Generation) return;
            ApplySelection(snapshot, batch.Inputs, sent: device == null);
            if (device != null && ViewModel.DeviceCards.Contains(device)) _transfer.ExpandDevice(device);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_closing && generation == ViewModel.SendHistory.Generation)
                ViewModel.Error = device == null ? "无法发送所选项目，请检查设备连接或重新选择。"
                    : "无法添加所选项目，请检查文件权限或重新选择。";
        }
        finally
        {
            if (!_closing) _pendingCard.IsEnabled = true;
        }
    }

    private void ClearExplorerSelection()
    {
        CancelExplorerLaunch();
        _pendingDetails.Hide();
        _pendingPaths.Clear();
        UpdateExplorerSelection();
    }

    private void ApplySelection(PendingPath[] snapshot, IReadOnlyList<FileSelection.InputResult> inputs, bool sent)
    {
        if (!snapshot.Select(item => item.Path).SequenceEqual(inputs.Select(input => input.Path))) return;
        var completed = new HashSet<PendingPath>();
        for (int i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            var result = inputs[i];
            if (result.Complete)
            {
                completed.Add(item);
                continue;
            }
            item.Selected = false;
            item.PartiallyProcessed |= result.HasFiles;
            item.Reason = result.Reason;
            if (result.HasFiles)
            {
                var prefix = sent ? "已发送部分文件。" : "部分文件已在待发列表中。";
                item.Reason = prefix + result.Reason + "勾选后会重新读取整个文件夹。";
            }
        }
        _pendingPaths.RemoveAll(completed.Contains);
        UpdateExplorerSelection();
    }

    private void UpdateExplorerSelection()
    {
        int count = _pendingPaths.Count(item => item.Selected);
        _pendingSend.IsEnabled = count > 0 && ViewModel.IsSignedIn && !ViewModel.IsChangingAccount && ViewModel.HasDevices;
        _pendingCard.Visibility = _pendingPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pendingSummary.Text = _pendingPaths.Count switch
        {
            0 => "",
            _ when count != _pendingPaths.Count => $"已选 {count}/{_pendingPaths.Count} 项 · 点击修改",
            1 => _pendingPaths[0].Path,
            _ => $"已选 {count} 项 · {Path.GetFileName(_pendingPaths[0].Path)}"
        };
        int remaining = _pendingPaths.Count(item => item.Reason != null);
        _pendingNotice.Visibility = remaining == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (remaining == 0) return;
        _pendingNotice.Text = _pendingPaths.Any(item => item.PartiallyProcessed)
            ? $"有 {remaining} 项未全部处理。请单独选择遗漏的文件，重新勾选文件夹会包含已处理的文件。"
            : $"有 {remaining} 项已跳过，点击清单查看原因并重新勾选。";
    }

    // 资源管理器和托盘共用内存清单。仅在预览或添加到设备时读取文件。
    private bool QueueExplorerFiles(string[] paths)
    {
        if (paths.Length > DesktopLaunch.MaxPaths ||
            paths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
        {
            ViewModel.Error = "请选择最多 1000 项本地文件或文件夹。";
            return false;
        }
        var additions = paths.Except(_pendingPaths.Select(item => item.Path), StringComparer.OrdinalIgnoreCase).ToArray();
        if (_pendingPaths.Count + additions.Length > DesktopLaunch.MaxPaths ||
            _pendingPaths.Sum(item => item.Path.Length) + additions.Sum(path => (long)path.Length) >
                DesktopLaunch.MaxPathCharacters)
        {
            ViewModel.Error = DesktopLaunch.TooManyPaths;
            return false;
        }
        // 外部入口重新选中跳过的项目时恢复勾选。部分处理过的目录需要在清单内明确勾选。
        var requested = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _pendingPaths)
        {
            if (!item.PartiallyProcessed && requested.Contains(item.Path)) item.Selected = true;
        }
        _pendingPaths.AddRange(additions.Select(path => new PendingPath(path)));
        if (_pendingDetails.Content != null) _pendingDetails.Content = PendingList();
        UpdateExplorerSelection();
        return true;
    }

    private async void AddExplorerFiles_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: DeviceViewModel device } ||
            _pendingPaths.Count == 0 || !_pendingCard.IsEnabled || !CanUseTarget(device)) return;
        await SendPendingSelectionAsync(CheckedPaths(), device);
    }
}
