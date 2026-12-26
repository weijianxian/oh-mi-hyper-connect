using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private readonly List<string> _pendingPaths = [];
    private readonly ContentControl _pendingCard = new()
    {
        Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _pendingSummary = new() { TextTrimming = TextTrimming.CharacterEllipsis };

    private ContentControl ExplorerSelection()
    {
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, MaxWidth = 360, MaxHeight = 260 }
            .Named("资源管理器中选择的文件和文件夹");
        var details = new Flyout { Content = list };
        details.Opening += (_, _) => list.ItemsSource = _pendingPaths.ToArray();
        details.Closed += (_, _) => list.ItemsSource = null;
        var selected = new Button
        {
            Style = Style("SubtleButtonStyle"), Content = _pendingSummary, Flyout = details,
            HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch
        }.Tip("查看已选项目");

        var devices = new MenuFlyout();
        devices.Opening += (_, _) =>
        {
            devices.Items.Clear();
            foreach (var device in ViewModel.DeviceCards)
            {
                var item = new MenuFlyoutItem
                {
                    Text = $"添加到 {device.DeviceName} 的待发列表", IsEnabled = device.Sender.CanEditFiles, Tag = device
                };
                item.Click += AddExplorerFiles_Click;
                devices.Items.Add(item);
            }
        };
        var add = new SplitButton { Content = "选择设备", Flyout = devices }
            .Named("预览并选择接收设备")
            .Bind(Control.IsEnabledProperty, ViewModel, nameof(ViewModel.HasDevices));
        add.Click += async (_, _) =>
        {
            if (_closing || !_pendingCard.IsEnabled || _pendingPaths.Count == 0) return;
            var selection = _pendingPaths.ToArray();
            _pendingCard.IsEnabled = false;
            try
            {
                if (await SendToDevicesAsync(selection, _lifetime.Token)) RemoveExplorerSelection(selection);
            }
            finally { _pendingCard.IsEnabled = true; }
        };
        var clear = new Button { Content = Glyph("\uE711", 14), Style = Style("SubtleButtonStyle") }
            .Named("清空来自资源管理器的选择").Tip("清空")
            .OnClick((_, _) => ClearExplorerSelection());
        _pendingCard.Content = Card(Columns(6, [Star, Auto, Auto], selected, add, clear));
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.IsSignedIn) && !ViewModel.IsSignedIn)
                ClearExplorerSelection();
        };
        return _pendingCard;
    }

    private void ClearExplorerSelection()
    {
        _pendingPaths.Clear();
        UpdateExplorerSelection();
    }

    private void RemoveExplorerSelection(string[] selection)
    {
        var added = selection.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pendingPaths.RemoveAll(added.Contains);
        UpdateExplorerSelection();
    }

    private void UpdateExplorerSelection()
    {
        _pendingCard.Visibility = _pendingPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pendingSummary.Text = _pendingPaths.Count switch
        {
            0 => "",
            1 => _pendingPaths[0],
            _ => $"已选 {_pendingPaths.Count} 项 · {Path.GetFileName(_pendingPaths[0])}"
        };
    }

    // 来自其他进程的参数只形成内存清单。选定设备后才读取文件，仍需主动点击发送。
    private void QueueExplorerFiles(string[] paths)
    {
        if (!ReferenceEquals(_navigation.SelectedItem, _transferItem)) _navigation.SelectedItem = _transferItem;
        else if (_history.Visibility == Visibility.Visible) ShowPage(_transferItem);
        if (paths.Any(path => !Path.IsPathFullyQualified(path)) || paths.Length > 1000)
        {
            ViewModel.Error = "请在资源管理器中选择最多 1000 项本地文件或文件夹。";
            return;
        }
        var additions = paths.Except(_pendingPaths, StringComparer.OrdinalIgnoreCase).ToArray();
        if (_pendingPaths.Count + additions.Length > 1000)
        {
            ViewModel.Error = "已选项目超过 1000 项，请先处理上一批文件。";
            return;
        }
        _pendingPaths.AddRange(additions);
        UpdateExplorerSelection();
    }

    private async void AddExplorerFiles_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: DeviceViewModel device } ||
            _pendingPaths.Count == 0 || !_pendingCard.IsEnabled || !CanUseTarget(device)) return;
        var selection = _pendingPaths.ToArray();
        var before = device.Sender.Files.Count;
        _pendingCard.IsEnabled = false;
        try
        {
            await device.Sender.SelectFilesAsync(selection, sendImmediately: false, _lifetime.Token);
            if (_closing || !ViewModel.DeviceCards.Contains(device) || device.Sender.Files.Count <= before) return;
            RemoveExplorerSelection(selection);
            _transfer.ExpandDevice(device);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { ViewModel.Error = "无法添加所选项目，请检查文件权限或重新选择。"; }
        finally { _pendingCard.IsEnabled = true; }
    }
}
