using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class NotificationAppPicker
{
    private enum Filter { All, Selected, Unselected, Recent, NotArrived, Arrived, Pending, Confirmed, Missing, Failed }

    private readonly DeviceViewModel _model;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, AppChoice> _entries = new(StringComparer.Ordinal);
    private readonly TextBox _search = new TextBox
    {
        PlaceholderText = "搜索名称或包名", MaxLength = NotificationApps.MaximumLength,
        MinWidth = 0, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    }.Named("搜索应用名称或 Android 包名");
    private readonly ComboBox _filter = new ComboBox
    {
        Items = { "全部", "已选择", "未选择", "最近应用", "未到达", "已到达", "待确认", "已确认", "未安装", "显示失败" },
        SelectedIndex = 0, MinWidth = 104
    }.Named("筛选应用");
    private readonly CheckBox _all = new() { IsThreeState = true, AccessKey = "A", MinWidth = 0 };
    private readonly Button _clear = new Button { Content = "取消勾选", Style = Style("SubtleButtonStyle") }
        .Named("取消勾选全部匹配项");
    private readonly Button _invert = new Button { Content = "反选", Style = Style("SubtleButtonStyle") }
        .Named("反选全部匹配项");
    private readonly Button _fetch = new() { Content = "从手机获取最近应用", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _fetchStatus = Detail().Live();
    private readonly TextBlock _empty = Detail().Live();
    private readonly StackPanel _choices = Stack(2);
    private readonly TextBox _custom = new TextBox
    {
        PlaceholderText = "每行一个，如 com.example.app",
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72, MaxHeight = 132,
        IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, Visibility = Visibility.Collapsed
    }.Named("添加 Android 包名，每行一个");
    private readonly TextBlock _selection = Detail().Live();
    private readonly Button _apply = new() { Content = "保存", AccessKey = "S", Style = Style("AccentButtonStyle") };
    private readonly Button _arrivals = new Button
    {
        Style = Style("SubtleButtonStyle"), HorizontalAlignment = HorizontalAlignment.Right,
        Visibility = Visibility.Collapsed
    }.Tip("查看本次收到通知的应用，包含 Windows 显示失败的应用");
    private readonly ScrollViewer _scroll;
    private readonly Grid _view;
    private readonly HashSet<string> _manual = new(StringComparer.Ordinal);
    private bool _invalidLength;
    private string[] _packages = [];

    internal static Button Create(DeviceViewModel? model)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = "选择应用", TextWrapping = TextWrapping.Wrap },
            IsEnabled = model != null
        }.Named("选择同步通知的应用");
        if (model == null) return button;

        var flyout = new Flyout();
        CancellationTokenSource? lifetime = null;
        NotificationAppPicker? picker = null;
        button.Flyout = flyout;
        button.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName));
        flyout.Opening += (_, _) =>
        {
            Clear();
            lifetime = new CancellationTokenSource();
            picker = new NotificationAppPicker(model, flyout, button.XamlRoot, lifetime.Token);
            flyout.Content = picker._view;
            model.DeviceStatusDismissed += Dismiss;
        };
        flyout.Closing += (_, _) => Clear();
        flyout.Closed += (_, _) =>
        {
            Clear();
            flyout.Content = null;
        };
        button.Unloaded += (_, _) => Dismiss();
        return button;

        // 切换设备、离开设备页或结束会话时立即停止查询和解码，不等待关闭动画。
        void Dismiss()
        {
            Clear();
            flyout.Hide();
        }

        void Clear()
        {
            model.DeviceStatusDismissed -= Dismiss;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            picker?.ClearIcons();
            picker = null;
        }
    }

    private NotificationAppPicker(DeviceViewModel model, Flyout flyout, XamlRoot root, CancellationToken token)
    {
        _model = model;
        _token = token;
        var width = Math.Clamp(root.Size.Width - 80, 236, 348);
        var header = Stack(4, Columns(8, [Star, Auto], _search, _filter),
            Columns(2, [Star, Auto, Auto], _all, _invert, _clear));
        AutomationProperties.SetHelpText(_all, "只更改当前筛选结果，保留其他勾选和手填包名");
        var add = new Button { Content = "填写包名" };
        add.Click += (_, _) =>
        {
            bool expand = _custom.Visibility == Visibility.Collapsed;
            _custom.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            add.Content = expand ? "收起包名" : "填写包名";
            if (expand) _custom.Focus(FocusState.Programmatic);
        };
        _fetchStatus.Visibility = Visibility.Collapsed;
        FrameworkElement actions = width < 280 ? Stack(4, _fetch, add) : Columns(6, [Star, Auto], _fetch, add);
        _scroll = Page(Stack(6, actions, _custom, _fetchStatus, _empty, _choices));
        _scroll.Padding = new Thickness(0, 0, 12, 0);
        var cancel = new Button { Content = "取消" }.OnClick((_, _) => flyout.Hide());
        var footer = Stack(6, _selection, Columns(6, [Auto, Star], Inline(8, _apply, cancel), _arrivals));
        _view = Rows([Auto, Star, Auto], header, _scroll, footer);
        _view.RowSpacing = 6;
        _view.Width = width;
        _view.Height = Math.Clamp(root.Size.Height - 96, 216, 512);
        _view.Loaded += (_, _) =>
        {
            _model.PropertyChanged += OnStateChanged;
            UpdateStatuses();
        };
        _view.Unloaded += (_, _) => _model.PropertyChanged -= OnStateChanged;

        var saved = model.NotificationPackages;
        foreach (var (package, name) in NotificationAppNames.Presets)
            Add(package, name, saved.Contains(package));
        foreach (var package in saved.Except(NotificationAppNames.Presets.Keys, StringComparer.Ordinal))
            Add(package, package, true);

        _all.Click += (_, _) => ToggleMatches(_entries.Values.Any(item => item.Visible && !item.Checked));
        _clear.Click += (_, _) => ToggleMatches(false);
        _invert.Click += (_, _) => ToggleMatches(null);
        _search.TextChanged += (_, _) => Refresh(resetScroll: true);
        _filter.SelectionChanged += (_, _) => Refresh(resetScroll: true);
        _arrivals.Click += (_, _) =>
        {
            _search.Text = "";
            _filter.SelectedIndex = (int)Filter.Arrived;
            _scroll.ChangeView(null, 0, null, true);
        };
        _fetch.Click += FetchRecentApps;
        _custom.TextChanged += (_, _) => ReadCustomPackages();
        _apply.Click += (_, _) =>
        {
            if (_token.IsCancellationRequested || !_apply.IsEnabled) return;
            model.SetNotificationPackages(_packages);
            flyout.Hide();
        };
        Refresh();
    }

    private AppChoice Add(string package, string name, bool selected)
    {
        var entry = new AppChoice(package, name, selected);
        entry.Box.Click += (_, _) => Refresh(changed: [entry]);
        _entries.Add(package, entry);
        _choices.Children.Add(entry.Box);
        return entry;
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_model.NotificationState) && !_token.IsCancellationRequested)
            UpdateStatuses();
    }

    private void UpdateStatuses()
    {
        foreach (var item in _entries.Values) item.UpdateStatus(_model);
        var count = _model.NotificationState?.Deliveries.Count ?? 0;
        _arrivals.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _arrivals.Content = $"已到达 {count}";
        _arrivals.Named($"查看本次已收到通知的 {count} 个应用");
        Refresh();
    }

    private async void FetchRecentApps(object sender, RoutedEventArgs args)
    {
        if (_token.IsCancellationRequested || !_fetch.IsEnabled) return;
        _fetch.IsEnabled = false;
        _fetchStatus.Visibility = Visibility.Visible;
        _fetchStatus.Text = "正在获取最近应用…";
        RefreshMatches();
        try
        {
            var apps = await _model.GetRecentAppsAsync(_token);
            if (_token.IsCancellationRequested) return;
            ShowRecentApps(apps);
            await ShowIconsAsync(apps);
        }
        catch (Exception error)
        {
            if (_token.IsCancellationRequested) return;
            _fetchStatus.Text = error switch
            {
                TimeoutException => "手机响应超时，可重试或手动填写包名。",
                NotSupportedException => "当前连接不支持获取最近应用，可手动填写包名。",
                OperationCanceledException => "已取消获取最近应用。",
                _ => "无法获取最近应用，可重试或手动填写包名。"
            };
            return;
        }
        finally
        {
            if (!_token.IsCancellationRequested) _fetch.IsEnabled = true;
        }
    }

    private void ShowRecentApps(IReadOnlyList<RecentPhoneApp> apps)
    {
        ClearIcons();
        foreach (var item in _entries.Values) item.Recent = false;
        var added = 0;
        foreach (var app in apps)
        {
            if (!NotificationApps.IsPackageName(app.PackageName)) continue;
            if (!_entries.TryGetValue(app.PackageName, out var item))
            {
                item = Add(app.PackageName, app.PackageName, false);
                added++;
            }
            item.Recent = true;
            item.SetPhoneName(app.Name);
        }
        // 刷新只保留本次返回的候选项和用户选择，避免反复查询后无限累积最近使用记录。
        foreach (var item in _entries.Values.Where(item => !item.Recent && !item.Checked &&
            !NotificationAppNames.Presets.ContainsKey(item.Package) && !_model.NotificationPackages.Contains(item.Package)).ToArray())
        {
            _choices.Children.Remove(item.Box);
            _entries.Remove(item.Package);
        }
        var count = _entries.Values.Count(item => item.Recent);
        _fetchStatus.Text = count == 0 ? "手机未返回最近应用，可手动填写包名。" : $"最近应用 {count} 个，新增 {added} 个可选项";
        if (count > 0 && _filter.SelectedIndex == (int)Filter.All && string.IsNullOrWhiteSpace(_search.Text))
            _filter.SelectedIndex = (int)Filter.Recent;
        UpdateStatuses();
    }

    private void ToggleMatches(bool? selected)
    {
        // 在改变勾选之前固定范围，避免“已选择”等筛选器在批量操作中改变结果。
        var changed = _entries.Values.Where(item => item.Visible && item.Checked != selected).ToArray();
        foreach (var item in changed) item.Box.IsChecked = !item.Checked;
        Refresh(changed: changed);
    }

    private void ReadCustomPackages()
    {
        // 粘贴长清单时只保留判断是否超限所需的包名，不截断包名提交。
        _manual.Clear();
        _invalidLength = false;
        var text = _custom.Text.AsSpan();
        foreach (var part in text.SplitAny("\r\n,，;；".AsSpan()))
        {
            var package = text[part].Trim();
            if (package.IsEmpty) continue;
            if (package.Length > NotificationApps.MaximumLength)
            {
                _invalidLength = true;
                break;
            }
            _manual.Add(package.ToString());
            if (_manual.Count > NotificationApps.MaximumCount) break;
        }
        Refresh();
    }

    private void Refresh(bool resetScroll = false, AppChoice[]? changed = null)
    {
        var selected = _entries.Values.Where(item => item.Checked).Select(item => item.Package).ToArray();
        var packages = selected.Union(_manual, StringComparer.Ordinal).ToArray();
        if (changed != null && packages.Length > NotificationApps.MaximumCount && packages.Length > _packages.Length)
        {
            // 超限时整次撤回，不按显示顺序擅自选取其中一部分。
            foreach (var item in changed) item.Box.IsChecked = !item.Checked;
            RefreshMatches();
            _selection.Text = $"最多 {NotificationApps.MaximumCount} 个应用，请缩小范围或取消部分勾选。";
            return;
        }

        _packages = packages;
        _apply.IsEnabled = !_invalidLength && NotificationApps.IsValid(packages);
        var manual = packages.Length - selected.Length;
        var summary = $"已选 {packages.Length} / {NotificationApps.MaximumCount} 个应用";
        _selection.Text = packages.Length switch
        {
            _ when _invalidLength => $"手填包名最多 {NotificationApps.MaximumLength} 个字符，请修改后再保存。",
            0 => "请至少选择一个应用或填写包名",
            > NotificationApps.MaximumCount => $"最多选择 {NotificationApps.MaximumCount} 个应用，请减少勾选或手填包名。",
            _ when !_apply.IsEnabled => $"请检查包名格式，每个包名最多 {NotificationApps.MaximumLength} 个字符",
            _ when manual > 0 => $"{summary}，含 {manual} 个手填包名",
            _ => summary
        };
        RefreshMatches();
        if (resetScroll) _scroll.ChangeView(null, 0, null, true);
    }

    private void RefreshMatches()
    {
        var filter = (Filter)_filter.SelectedIndex;
        var query = _search.Text.Trim();
        int matches = 0, checkedCount = 0;
        foreach (var item in _entries.Values)
        {
            item.Visible = item.Matches(query, filter);
            if (!item.Visible) continue;
            matches++;
            if (item.Checked) checkedCount++;
        }
        _all.Content = $"全选 ({matches})";
        _all.IsEnabled = _invert.IsEnabled = matches > 0;
        _all.IsChecked = checkedCount == 0 ? false : checkedCount == matches ? true : null;
        _clear.IsEnabled = checkedCount > 0;
        var waitingForRecent = filter == Filter.Recent && _entries.Values.All(item => !item.Recent);
        _empty.Visibility = matches == 0 && !(waitingForRecent && _fetchStatus.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;
        _empty.Text = filter switch
        {
            Filter.Selected when _manual.Count > 0 && query.Length == 0 => "手填的应用可在包名输入框中修改。",
            Filter.Recent when waitingForRecent => "请先从手机获取最近应用。",
            _ when _filter.SelectedIndex >= (int)Filter.NotArrived && _model.NotificationState == null =>
                "通知同步开始后可查看本次收件状态。",
            _ => "没有匹配的应用，请调整搜索或筛选条件。"
        };
    }

    private sealed class AppChoice
    {
        private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _package = Detail();
        private readonly TextBlock _status = Detail().Centered();
        private NotificationAppState _state;
        private string? _phoneName;

        internal AppChoice(string package, string name, bool selected)
        {
            Package = package;
            _name.Text = name;
            _package.Text = package;
            _package.TextWrapping = TextWrapping.NoWrap;
            _package.TextTrimming = TextTrimming.CharacterEllipsis;
            _package.Visibility = package == name ? Visibility.Collapsed : Visibility.Visible;
            _status.Margin = new Thickness(6, 0, 0, 0);
            AutomationProperties.SetAccessibilityView(Icon, AccessibilityView.Raw);
            Box = new CheckBox
            {
                Content = Columns(0, [Auto, Star, Auto], Icon, Stack(0, _name, _package).Centered(), _status),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinWidth = 0, IsChecked = selected
            }.Named(name);
        }

        internal string Package { get; }
        internal CheckBox Box { get; }
        internal Image Icon { get; } = new()
        {
            Width = 28, Height = 28, Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        internal bool Recent { get; set; }
        internal bool Checked => Box.IsChecked == true;
        internal bool Visible
        {
            get => Box.Visibility == Visibility.Visible;
            set => Box.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void SetPhoneName(string? name)
        {
            _phoneName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            if (_phoneName == null || NotificationAppNames.Presets.ContainsKey(Package)) return;
            _name.Text = _phoneName;
            _package.Visibility = _phoneName == Package ? Visibility.Collapsed : Visibility.Visible;
            Box.Named(_phoneName);
        }

        internal void UpdateStatus(DeviceViewModel model)
        {
            _state = model.GetNotificationAppState(Package);
            _status.Text = _state switch
            {
                NotificationAppState.Pending => "待确认",
                NotificationAppState.NotInstalled => "未安装",
                NotificationAppState.Confirmed => "已确认",
                NotificationAppState.Received => "已收到",
                NotificationAppState.DisplayFailed => "显示失败",
                _ => ""
            };
            var detail = _state switch
            {
                NotificationAppState.Confirmed => "已确认，等待首条通知",
                NotificationAppState.DisplayFailed => $"已到达，{model.NotificationState?.Deliveries.GetValueOrDefault(Package)}",
                _ => _status.Text
            };
            var help = detail.Length == 0 ? Package : $"{Package}，{detail}";
            AutomationProperties.SetHelpText(Box, help);
            Box.Tip(_name.Text == Package ? help : $"{_name.Text}\n{help}");
        }

        internal bool Matches(string query, Filter filter)
        {
            if (!Package.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !_name.Text.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                _phoneName?.Contains(query, StringComparison.OrdinalIgnoreCase) != true) return false;
            return filter switch
            {
                Filter.Selected => Checked,
                Filter.Unselected => !Checked,
                Filter.Recent => Recent,
                Filter.NotArrived => _state is NotificationAppState.Pending or NotificationAppState.Confirmed,
                Filter.Arrived => _state is NotificationAppState.Received or NotificationAppState.DisplayFailed,
                Filter.Pending => _state == NotificationAppState.Pending,
                Filter.Confirmed => _state == NotificationAppState.Confirmed,
                Filter.Missing => _state == NotificationAppState.NotInstalled,
                Filter.Failed => _state == NotificationAppState.DisplayFailed,
                _ => true
            };
        }
    }
}
