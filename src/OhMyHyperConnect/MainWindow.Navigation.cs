using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private readonly Grid _root;
    private readonly DevicesPage _devices;
    private readonly TransferPage _transfer;
    private readonly Grid _history;
    private readonly SettingsPage _settings;
    private readonly NavigationViewItem _devicesItem = new() { Content = "我的设备", Icon = Glyph("\uE772", 16) };
    private readonly NavigationViewItem _transferItem = new() { Content = "文件互传", Icon = Glyph("\uE8AB", 16) };
    private readonly NavigationViewItem _historyItem = new() { Content = "传输记录", Icon = Glyph("\uE81C", 16) };
    private readonly NavigationViewItem _settingsItem = new() { Content = "设置", Icon = new SymbolIcon(Symbol.Setting) };
    private readonly TextBlock _pageTitle = Heading("文件互传", AutomationHeadingLevel.Level1);
    private readonly TextBlock _folderLabel = new() { Text = "打开接收文件夹" };
    private readonly Button _openFolderButton = new();
    private readonly Button _toggle = new()
    {
        Style = Style("PaneToggleButtonStyle"),
        HorizontalAlignment = HorizontalAlignment.Left,
        Width = 48
    };
    private readonly NavigationView _navigation;

    private NavigationView CreateNavigation() => new()
    {
        PaneDisplayMode = NavigationViewPaneDisplayMode.Auto,
        OpenPaneLength = 268,
        ExpandedModeThresholdWidth = 800,
        CompactModeThresholdWidth = 560,
        IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
        IsPaneToggleButtonVisible = false,
        IsSettingsVisible = false,
        AlwaysShowHeader = false,
        Resources =
        {
            ["NavigationViewContentBackground"] = new SolidColorBrush(Colors.Transparent),
            ["NavigationViewContentGridBorderThickness"] = new Thickness(0),
            ["NavigationViewMinimalContentGridBorderThickness"] = new Thickness(0),
            ["NavigationViewMinimalContentMargin"] = new Thickness(0, 44, 0, 0)
        },
        PaneCustomContent = new Button
        {
            Margin = new Thickness(12, 4, 12, 16),
            Padding = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Style = Style("SubtleButtonStyle"),
            Content = Columns(14, [Auto, Star], AccountView.Avatar(ViewModel, 52), AccountView.Identity(ViewModel))
        }.OnClick(Profile_Click)
            .Bind(AutomationProperties.NameProperty, ViewModel, nameof(ViewModel.AccountButtonName))
            .Bind(AutomationProperties.HelpTextProperty, ViewModel, nameof(ViewModel.AccountStatus)),
        MenuItems = { _devicesItem, _transferItem, _historyItem },
        PaneFooter = _toggle.OnClick(TogglePane_Click),
        FooterMenuItems = { _settingsItem }
    };

    private Grid BuildShell()
    {
        _navigation.SelectionChanged += ShellNavigation_SelectionChanged;
        _navigation.DisplayModeChanged += (_, _) => UpdatePane();
        _navigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdatePane());
        UpdatePane();

        var layout = PageLayout();
        _navigation.Content = layout;
        var root = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            AllowDrop = true,
            Children = { _navigation }
        };
        root.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 600;
            if (args.PreviousSize.Width > 0 && narrow == (args.PreviousSize.Width < 600)) return;
            layout.Padding = narrow ? new Thickness(16, 12, 16, 0) : new Thickness(32, 16, 32, 0);
            _folderLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            _transfer.SetNarrow(narrow);
        };
        return root;
    }

    private Grid PageLayout()
    {
        _openFolderButton.Content = Inline(8, Glyph("\uE8B7", 16), _folderLabel);
        _openFolderButton.OnClick(OpenFolder_Click).Tip(ViewModel.Destination).Named("打开接收文件夹");
        var refresh = new Grid { Children = { _devices.RefreshButton } }
            .Bind(UIElement.VisibilityProperty, _devices.View, nameof(UIElement.Visibility));
        var header = Columns(12, [Star, Auto], new Grid { Children = { _pageTitle, _devices.Title } },
            new Grid { Children = { _openFolderButton, refresh } }.Centered());
        header.Margin = new Thickness(0, 0, 0, 24);
        var error = new InfoBar { Margin = new Thickness(0, 0, 0, 12), Severity = InfoBarSeverity.Error }
            .Bind(InfoBar.MessageProperty, ViewModel, nameof(ViewModel.Error))
            .Bind(InfoBar.IsOpenProperty, ViewModel, nameof(ViewModel.HasError))
            .VisibleWhen(ViewModel, nameof(ViewModel.HasError));
        error.CloseButtonClick += Error_CloseButtonClick;
        _history.Visibility = _settings.View.Visibility = Visibility.Collapsed;
        var pages = new Grid { Children = { _devices.View, _transfer.View, _history, _settings.View } };
        var layout = Rows([Auto, Auto, Star], header, error, pages);
        layout.MaxWidth = 1060;
        layout.Padding = new Thickness(32, 16, 32, 0);
        return layout;
    }

    private void UpdatePane()
    {
        var open = _navigation.IsPaneOpen;
        _navigation.PaneCustomContent.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        _navigation.IsPaneToggleButtonVisible =
            _navigation.DisplayMode == NavigationViewDisplayMode.Minimal && !open;
        var label = open ? "折叠侧栏" : "展开侧栏";
        _toggle.Named(label).Tip(label);
    }

    private void TogglePane_Click(object sender, RoutedEventArgs args) =>
        _navigation.IsPaneOpen = !_navigation.IsPaneOpen;

    private void ShellNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem selected)
        {
            return;
        }

        _pageTitle.Visibility = selected == _devicesItem ? Visibility.Collapsed : Visibility.Visible;
        if (selected != _devicesItem) _pageTitle.Text = selected.Content.ToString();
        _devices.Title.Visibility = selected == _devicesItem ? Visibility.Visible : Visibility.Collapsed;
        _devices.View.Visibility = selected == _devicesItem ? Visibility.Visible : Visibility.Collapsed;
        _transfer.View.Visibility = selected == _transferItem ? Visibility.Visible : Visibility.Collapsed;
        _history.Visibility = selected == _historyItem ? Visibility.Visible : Visibility.Collapsed;
        _settings.View.Visibility = selected == _settingsItem ? Visibility.Visible : Visibility.Collapsed;
        _openFolderButton.Visibility = selected == _transferItem || selected == _historyItem
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SendToDevice(TransferDevice device)
    {
        if (_closing || !ViewModel.Devices.Contains(device)) return;

        ViewModel.SelectedDevice = device;
        NavigateTo(_transferItem, _transfer.ChooseFilesButton);
    }

    private void Profile_Click(object sender, RoutedEventArgs args) => NavigateTo(_settingsItem);

    private void ShowHistory_Click(object sender, RoutedEventArgs args) => NavigateTo(_historyItem);

    private void NavigateTo(NavigationViewItem page, FrameworkElement? section = null)
    {
        if (!page.IsSelected)
        {
            _navigation.SelectedItem = page;
        }
        if (_navigation.DisplayMode != NavigationViewDisplayMode.Expanded)
        {
            _navigation.IsPaneOpen = false;
        }

        if (page == _settingsItem)
        {
            _settings.View.ChangeView(null, 0, null, disableAnimation: true);
        }
        else if (section is not null)
        {
            // 用托管回调等待页面切换，避免 WinRT 把控件本身当成调度委托。
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closing && page.IsSelected && section.IsLoaded)
                {
                    section.StartBringIntoView();
                }
            });
        }
    }
}
