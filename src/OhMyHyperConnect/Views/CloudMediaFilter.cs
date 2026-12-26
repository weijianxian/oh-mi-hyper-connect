using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal enum CloudMediaOrder { Original, Newest, Oldest, NameAscending, NameDescending, Largest, Smallest, Longest, Shortest }

/// <summary>对当前页或已取回的查找结果做本地筛选和排序。</summary>
internal sealed record CloudMediaFilter(CloudLibraryQuery Query, CloudMediaOrder Order = CloudMediaOrder.Original)
{
    internal CloudMediaFilter() : this(new CloudLibraryQuery()) { }

    internal bool IsDefault => !Query.IsFiltered && !Query.UseCloudTime && Order == CloudMediaOrder.Original;

    internal IReadOnlyList<CloudServiceItem> Apply(IReadOnlyList<CloudServiceItem> items)
    {
        if (IsDefault) return items;
        var matches = items.Where(Query.Matches);
        var byName = StringComparer.Create(CultureInfo.CurrentCulture,
            CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        var ordered = Order switch
        {
            CloudMediaOrder.Newest => matches.OrderByDescending(Query.TimeOf),
            CloudMediaOrder.Oldest => matches.OrderBy(item => Query.TimeOf(item) == null).ThenBy(Query.TimeOf),
            CloudMediaOrder.NameAscending => matches.OrderBy(item => item.Name, byName),
            CloudMediaOrder.NameDescending => matches.OrderByDescending(item => item.Name, byName),
            CloudMediaOrder.Largest => matches.OrderByDescending(item => item.Size),
            CloudMediaOrder.Smallest => matches.OrderBy(item => item.Size == null).ThenBy(item => item.Size),
            CloudMediaOrder.Longest => matches.OrderByDescending(item => item.Recording?.DurationSeconds),
            CloudMediaOrder.Shortest => matches.OrderBy(item => item.Recording?.DurationSeconds == null)
                .ThenBy(item => item.Recording?.DurationSeconds),
            _ => matches
        };
        return ordered.ToArray();
    }

    internal FrameworkElement Editor(CloudService service, bool results, string? searchScope, double availableHeight,
        Action<CloudMediaFilter> apply)
    {
        var recordings = service == CloudService.Recordings;
        var name = new TextBox
        {
            Header = searchScope != null ? $"跨页查找 · {searchScope}" : results ? "在结果中按名称筛选" : "在本页按名称查找",
            Text = Query.Name, MaxLength = 256,
            PlaceholderText = service switch
            {
                CloudService.Recordings => "录音名称或应用来源",
                CloudService.Notes => "标题或摘要",
                _ => "名称包含…"
            },
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var from = new CalendarDatePicker
        {
            Header = service == CloudService.Notes ? "修改日期从" : "开始日期", PlaceholderText = "不限",
            Date = Query.From, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var to = new CalendarDatePicker
        {
            Header = service == CloudService.Notes ? "修改日期至" : "结束日期", PlaceholderText = "不限",
            Date = Query.To, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var order = new ComboBox
        {
            Header = results ? "结果排序" : "本页排序", HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { "云端顺序", "时间从新到旧", "时间从旧到新", "名称升序", "名称降序" }
        };
        if (service != CloudService.Albums)
        {
            order.Items.Add("大小从大到小");
            order.Items.Add("大小从小到大");
        }
        var content = Stack(10, name);
        ComboBox? category = null;
        ComboBox? time = null;
        if (recordings)
        {
            order.Items.Add("时长从长到短");
            order.Items.Add("时长从短到长");
            category = new ComboBox
            {
                Header = "录音类型", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "全部类型" }
            };
            foreach (var kind in Enum.GetValues<CloudRecordingKind>()) category.Items.Add(CloudRecordingInfo.NameOf(kind));
            category.SelectedIndex = Query.RecordingKind is { } selected ? (int)selected + 1 : 0;
            time = new ComboBox
            {
                Header = "日期依据", HorizontalAlignment = HorizontalAlignment.Stretch,
                Items = { "优先使用录制时间", "云端修改时间" }, SelectedIndex = Query.UseCloudTime ? 1 : 0
            };
            content.Children.Add(category);
            content.Children.Add(time);
        }
        order.SelectedIndex = (int)Order;
        var warning = Detail("结束日期不能早于开始日期。").Live();
        var confirm = new Button { Content = "应用", Style = Style("AccentButtonStyle") }
            .OnClick((_, _) => Submit());
        name.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter || !confirm.IsEnabled) return;
            args.Handled = true;
            Submit();
        };
        var reset = new Button { Content = "重置" }.OnClick((_, _) =>
        {
            if (searchScope == null) apply(new CloudMediaFilter());
            else
            {
                name.Text = "";
                from.Date = to.Date = null;
                if (category != null) category.SelectedIndex = 0;
                if (time != null) time.SelectedIndex = 0;
            }
        });
        content.Children.Add(from);
        content.Children.Add(to);
        content.Children.Add(warning);
        if (searchScope == null) content.Children.Add(order);
        else
        {
            content.Children.Add(Detail($"从第 1 页开始，最多查找 {CloudLibraryViewModel.SearchPageLimit} 页，" +
                $"保留前 {CloudLibraryViewModel.SearchItemLimit} 个匹配项。"));
            name.TextChanged += (_, _) => Validate();
            if (category != null) category.SelectionChanged += (_, _) => Validate();
        }
        from.DateChanged += (_, _) => Validate();
        to.DateChanged += (_, _) => Validate();
        Validate();
        content.Children.Add(Inline(8, confirm, reset));
        var editor = Page(content);
        editor.Width = 236;
        editor.Padding = new Thickness(0, 0, 8, 0);
        editor.MaxHeight = Math.Clamp(availableHeight - 96, 144, 416);
        return editor;

        CloudLibraryQuery CurrentQuery() => new(name.Text.Trim(), from.Date, to.Date,
            category is { SelectedIndex: > 0 } ? (CloudRecordingKind)(category.SelectedIndex - 1) : null,
            time?.SelectedIndex == 1);

        void Submit() => apply(new CloudMediaFilter(CurrentQuery(), (CloudMediaOrder)order.SelectedIndex));

        void Validate()
        {
            var invalid = from.Date?.Date > to.Date?.Date;
            warning.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
            confirm.IsEnabled = !invalid;
            if (searchScope != null)
                confirm.Content = CurrentQuery().IsFiltered ? "跨页查找" : "查找全部";
        }
    }
}
