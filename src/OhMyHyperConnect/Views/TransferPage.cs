using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal enum FileSendAction { Folder, Paste, ChooseRecipients }
internal sealed record FileSendRequest(DeviceViewModel Device, FileSendAction Action);

internal sealed class TransferPage
{
    private readonly Dictionary<DeviceViewModel, Expander> _rows = [];
    private WeakReference<DeviceViewModel>? _pendingExpansion;
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal HyperlinkButton ShowHistoryButton { get; } = new() { Content = "查看全部" };

    internal TransferPage(MainViewModel model, TransferHistory history, RoutedEventHandler signIn,
        RoutedEventHandler chooseFiles, Action<DeviceViewModel, DragEventArgs> drop)
    {
        SignInButton = AccountView.SignIn(signIn);
        var devices = ItemList.Cards(8, model, nameof(model.DeviceCards), () => model.DeviceCards,
            device => FileDropTarget.Create(DeviceRow(device, chooseFiles, history), () => device, drop, device.Sender));
        var targets = new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                AccountView.ConnectionPrompt(SignInButton).VisibleWhen(model, nameof(model.IsSignedOut)),
                Stack(12, DevicePicker.Status(model), devices).VisibleWhen(model, nameof(model.IsSignedIn))
            }
        };
        View = Page(Stack(24, targets, history.Recent(ShowHistoryButton)));
    }

    internal void ExpandDevice(DeviceViewModel device)
    {
        _pendingExpansion = new(device);
        if (!_rows.TryGetValue(device, out var row)) return;
        row.IsExpanded = true;
        row.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsPending(device) || !row.IsLoaded) return;
            _pendingExpansion = null;
            row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
        });
    }

    private bool IsPending(DeviceViewModel device) =>
        _pendingExpansion != null && _pendingExpansion.TryGetTarget(out var pending) && pending == device;

    private Expander DeviceRow(DeviceViewModel device, RoutedEventHandler chooseFiles, TransferHistory history)
    {
        var name = new TextBlock
        {
            Style = Style("BodyStrongTextBlockStyle"),
            TextTrimming = TextTrimming.CharacterEllipsis
        }.Centered().Bind(TextBlock.TextProperty, device, nameof(device.DeviceName))
            .Bind(ToolTipService.ToolTipProperty, device, nameof(device.DeviceName));
        var summary = Detail().Bind(TextBlock.TextProperty, device.Sender, nameof(device.Sender.FileSummary))
            .VisibleWhen(device.Sender, nameof(device.Sender.HasFiles));
        var header = Columns(16, [Auto, Star],
            Glyph("\uE772", 20).Centered(), Stack(2, name, summary).Centered());
        header.MinHeight = 44;
        var row = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Header = header
        }.Bind(AutomationProperties.NameProperty, device, nameof(device.DeviceName));
        row.Content = FileSelection(device, chooseFiles, row, history);
        row.Loaded += (_, _) =>
        {
            _rows[device] = row;
            if (IsPending(device)) ExpandDevice(device);
        };
        row.Unloaded += (_, _) =>
        {
            if (_rows.GetValueOrDefault(device) == row) _rows.Remove(device);
        };
        return row;
    }

    private static StackPanel FileSelection(DeviceViewModel device, RoutedEventHandler chooseFiles, Expander row,
        TransferHistory history)
    {
        var sender = device.Sender;
        var files = ItemList.Files(sender.Files, "待发送文件", 228)
            .VisibleWhen(sender, nameof(sender.HasFiles))
            .Bind(Control.IsEnabledProperty, sender, nameof(sender.CanEditFiles));
        var fileLabel = new TextBlock { Text = "添加文件" };
        var folderLabel = new TextBlock { Text = "添加文件夹" };
        var choose = new Button
        {
            Tag = device,
            Content = Inline(6, Glyph("\uE710", 14), fileLabel)
        }.Named("添加文件").Tip("添加文件").OnClick(chooseFiles);
        var folder = new Button
        {
            Tag = new FileSendRequest(device, FileSendAction.Folder),
            Content = Inline(6, Glyph("\uE8B7", 16), folderLabel)
        }.Named("添加文件夹").Tip("添加文件夹，展开为文件清单").OnClick(chooseFiles);
        var paste = new Button
        {
            Tag = new FileSendRequest(device, FileSendAction.Paste),
            Content = Glyph("\uE77F", 16)
        }.Named("粘贴文件").Tip("粘贴文件或文件夹 (Ctrl+V)").OnClick(chooseFiles);
        paste.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.V, Modifiers = VirtualKeyModifiers.Control, ScopeOwner = row
        });
        var recipients = new MenuFlyoutItem
        {
            Text = "发送到多台设备…",
            Tag = new FileSendRequest(device, FileSendAction.ChooseRecipients)
        }.Bind(Control.IsEnabledProperty, sender, nameof(sender.CanSend));
        recipients.Click += chooseFiles;
        var retry = new MenuFlyoutItem { Visibility = Visibility.Collapsed };
        var menu = new MenuFlyout
        {
            Items =
            {
                recipients, retry,
                new MenuFlyoutItem { Text = "清空待发列表", Command = sender.ClearFilesCommand }
            }
        };
        menu.Opening += (_, _) =>
        {
            var count = sender.QueuedRetry?.Failures.Count ?? 0;
            retry.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            retry.Text = $"仅重试失败设备 ({count})…";
        };
        retry.Click += async (_, _) =>
        {
            if (sender.CanSend && sender.QueuedRetry is { } batch) await history.RetryBatchAsync(batch);
        };
        var options = new Button
        {
            Content = Glyph("\uE712", 16),
            Flyout = menu
        }.Named("更多发送选项").Tip("更多发送选项")
            .Bind(Control.IsEnabledProperty, sender, nameof(sender.CanSend));
        var add = Inline(4, choose, folder, paste, options);
        foreach (var button in new[] { choose, folder, paste, options })
        {
            button.Padding = new Thickness(9, 6, 9, 6);
            button.MinWidth = 36;
        }
        foreach (var button in new[] { choose, folder, paste })
            button.Bind(Control.IsEnabledProperty, sender, nameof(sender.CanEditFiles));
        var send = new Button
        {
            Content = Inline(8, Glyph("\uE724", 16), new TextBlock { Text = "发送" }),
            Style = Style("AccentButtonStyle"),
            Command = sender.SendCommand,
            MinWidth = 76
        }.Bind(AutomationProperties.HelpTextProperty, device, nameof(device.DeviceName));
        var actions = Columns(8, [Star, Auto], add, send);
        actions.SizeChanged += (_, args) =>
        {
            bool compact = args.NewSize.Width < 414;
            fileLabel.Visibility = folderLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        };
        return Stack(12,
            files,
            Detail().Live().Bind(TextBlock.TextProperty, sender, nameof(sender.Notice))
                .VisibleWhen(sender, nameof(sender.HasNotice)),
            actions);
    }
}
