using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Cloud;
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
    private readonly NavigationViewItem _driveItem = new() { Content = "云盘", Icon = Glyph("\uE753", 16) };
    private readonly NavigationViewItem _settingsItem = new() { Content = "设置", Icon = new SymbolIcon(Symbol.Setting) };
    private readonly TextBlock _pageTitle = Heading("文件互传", AutomationHeadingLevel.Level1);
    private readonly TextBlock _folderLabel = new() { Text = "打开接收文件夹" };
    private readonly Button _refreshButton;
    private readonly Grid _deviceActions = new();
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
        MenuItems =
        {
            _devicesItem,
            _transferItem,
            new NavigationViewItemSeparator { Margin = new Thickness(0, 4, 0, 4) },
            _driveItem,
            new NavigationViewItem { Content = "相册", Icon = Glyph("\uEB9F", 16), Tag = CloudService.Gallery },
            new NavigationViewItem { Content = "录音", Icon = Glyph("\uE720", 16), Tag = CloudService.Recordings },
            new NavigationViewItem { Content = "笔记", Icon = Glyph("\uE70B", 16), Tag = CloudService.Notes }
        },
        PaneFooter = _toggle.OnClick(TogglePane_Click),
        FooterMenuItems = { _settingsItem }
    };

    private Grid BuildShell()
    {
        _navigation.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is NavigationViewItem item) ShowPage(item);
        };
        _navigation.ItemInvoked += (_, args) =>
        {
            // 传输记录是互传子页。再次点击已选中的互传项时不会触发 SelectionChanged。
            if (args.InvokedItemContainer == _transferItem && _history.Visibility == Visibility.Visible)
                ShowPage(_transferItem);
        };
        _navigation.DisplayModeChanged += (_, _) => UpdatePane();
        _navigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdatePane());
        UpdatePane();

        var layout = PageLayout();
        _navigation.Content = layout;
        var root = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            Children = { _navigation }
        };
        root.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 600;
            if (args.PreviousSize.Width > 0 && narrow == (args.PreviousSize.Width < 600)) return;
            layout.Padding = narrow ? new Thickness(16, 12, 16, 0) : new Thickness(32, 16, 32, 0);
            _folderLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        };
        return root;
    }

    private Grid PageLayout()
    {
        _openFolderButton.Content = Inline(8, Glyph("\uE8B7", 16), _folderLabel);
        _openFolderButton.OnClick(OpenFolder_Click).Named("打开接收文件夹")
            .Bind(Control.IsEnabledProperty, ViewModel, nameof(ViewModel.CanUseReceiveFolder))
            .Bind(ToolTipService.ToolTipProperty, ViewModel, nameof(ViewModel.Destination));
        _deviceActions.Children.Add(_refreshButton.VisibleWhen(ViewModel, nameof(ViewModel.CanRefreshDevices)));
        _deviceActions.Children.Add(new Button { Content = "恢复互联" }.Named("恢复局域网互联")
            .VisibleWhen(ViewModel, nameof(ViewModel.IsLanPaused))
            .Bind(Control.IsEnabledProperty, ViewModel, nameof(ViewModel.CanChangeLanState))
            .OnClick(async (_, _) => await ChangeLanStateAsync(pause: false)));
        var title = new Grid { Children = { Columns(0, [Auto, Star], HistoryBackButton(), _pageTitle), _devices.Title } };
        var header = Columns(12, [Star, Auto], title, Inline(8, _deviceActions, _openFolderButton, _cloudPage.Actions));
        header.Margin = new Thickness(0, 0, 0, 24);
        var error = new InfoBar { Margin = new Thickness(0, 0, 0, 12), Severity = InfoBarSeverity.Error }
            .Bind(InfoBar.MessageProperty, ViewModel, nameof(ViewModel.Error))
            .Bind(InfoBar.IsOpenProperty, ViewModel, nameof(ViewModel.HasError))
            .VisibleWhen(ViewModel, nameof(ViewModel.HasError));
        error.CloseButtonClick += Error_CloseButtonClick;
        _history.Visibility = _settings.View.Visibility = Visibility.Collapsed;
        var transfers = Rows([Auto, Star], ExplorerSelection(), _transfer.View)
            .Bind(UIElement.VisibilityProperty, _transfer.View, nameof(UIElement.Visibility));
        var pages = new Grid { Children = { _devices.View, transfers, _cloudPage.View, _history, _settings.View } };
        var layout = Rows([Auto, Auto, Star], header, error, pages);
        layout.MaxWidth = 1060;
        layout.Padding = new Thickness(32, 16, 32, 0);
        return layout;
    }

    private Button HistoryBackButton()
    {
        var back = new Button
        {
            Content = Glyph("\uE72B", 16),
            Style = Style("SubtleButtonStyle"),
            Margin = new Thickness(0, 0, 8, 0)
        }.Named("返回文件互传").Tip("返回文件互传")
            .Bind(UIElement.VisibilityProperty, _history, nameof(UIElement.Visibility));
        _transfer.ShowHistoryButton.Click += (_, _) =>
        {
            ShowPage(_transferItem, showHistory: true);
            back.Focus(FocusState.Programmatic);
        };
        back.Click += (_, _) =>
        {
            ShowPage(_transferItem);
            _transfer.ShowHistoryButton.Focus(FocusState.Programmatic);
        };
        return back;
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

    private void ShowPage(NavigationViewItem selected, bool showHistory = false)
    {
        var showTransfer = selected == _transferItem && !showHistory;
        _pageTitle.Visibility = selected == _devicesItem ? Visibility.Collapsed : Visibility.Visible;
        _pageTitle.Text = showHistory ? "传输记录" : selected.Content.ToString();
        _devices.Title.Visibility = selected == _devicesItem ? Visibility.Visible : Visibility.Collapsed;
        _devices.View.Visibility = selected == _devicesItem ? Visibility.Visible : Visibility.Collapsed;
        ViewModel.SetDevicesPageActive(selected == _devicesItem);
        _transfer.View.Visibility = showTransfer ? Visibility.Visible : Visibility.Collapsed;
        _history.Visibility = showHistory ? Visibility.Visible : Visibility.Collapsed;
        _cloudPage.Select(selected == _driveItem, selected.Tag as CloudService?);
        _settings.View.Visibility = selected == _settingsItem ? Visibility.Visible : Visibility.Collapsed;
        _deviceActions.Visibility = selected == _devicesItem || showTransfer ? Visibility.Visible : Visibility.Collapsed;
        _openFolderButton.Visibility = selected == _transferItem ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Profile_Click(object sender, RoutedEventArgs args)
    {
        if (!_settingsItem.IsSelected) _navigation.SelectedItem = _settingsItem;
        if (_navigation.DisplayMode != NavigationViewDisplayMode.Expanded)
        {
            _navigation.IsPaneOpen = false;
        }
        _settings.View.ChangeView(null, 0, null, disableAnimation: true);
    }
}
