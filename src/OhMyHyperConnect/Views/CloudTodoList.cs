using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudTodoList
{
    private string _query = "";
    private int _filter;

    internal Grid Create(CloudServicePage page)
    {
        var search = new TextBox
        {
            PlaceholderText = "查找待办和子任务", Text = _query, MinWidth = 0, MaxLength = 256,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        }.Named("查找待办和子任务");
        var filter = new ComboBox
        {
            Items = { "全部", "未完成", "已完成", "有提醒" }, SelectedIndex = _filter, MinWidth = 106
        }.Named("待办状态");
        var count = Detail().Live();
        var list = ItemList.Create(page.Items, "云待办", Row);
        var view = Rows([Auto, Auto, Star], Columns(8, [Star, Auto], search, filter), count, list);
        view.RowSpacing = 8;
        var timer = view.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(180);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Apply();
        filter.SelectionChanged += (_, _) => Apply();
        search.TextChanged += (_, _) =>
        {
            _query = search.Text;
            timer.Stop();
            timer.Start();
        };
        view.Unloaded += (_, _) => timer.Stop();
        Apply();
        return view;

        void Apply()
        {
            timer.Stop();
            var query = _query.Trim();
            _filter = filter.SelectedIndex;
            var items = page.Items.Where(item =>
            {
                if (item.Todo is not { } todo || _filter == 1 && todo.Completed ||
                    _filter == 2 && !todo.Completed || _filter == 3 && todo.RemindAt == null) return false;
                return query.Length == 0 || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    todo.Steps.Any(step => step.Text.Contains(query, StringComparison.OrdinalIgnoreCase));
            }).ToArray();
            list.ItemsSource = items;
            var pending = items.Count(item => !item.Todo!.Completed);
            count.Text = items.Length == 0 ? "没有匹配的待办" :
                $"{pending} 项未完成 · {items.Length - pending} 项已完成";
        }
    }

    private static FrameworkElement Row(CloudServiceItem item)
    {
        var todo = item.Todo!;
        var details = new List<string>();
        if (todo.Completed && todo.CompletedAt is { } finished)
            details.Add($"完成于 {finished.ToLocalTime():yyyy/M/d HH:mm}");
        else if (!todo.Completed && todo.RemindAt is { } reminder)
            details.Add($"提醒 {reminder.ToLocalTime():yyyy/M/d HH:mm}");
        if (todo.Steps.Count != 0)
            details.Add($"{todo.Steps.Count(step => step.Completed)}/{todo.Steps.Count} 项子任务");
        var header = Stack(4, Line(item.Name, todo.Completed));
        if (details.Count != 0)
        {
            var detail = Detail(string.Join(" · ", details));
            detail.Margin = new Thickness(30, 0, 0, 0);
            header.Children.Add(detail);
        }
        if (todo.Steps.Count == 0) return Card(header);

        var expand = new Expander
        {
            Header = header, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        }.Named(item.Name);
        expand.Expanding += (_, _) =>
            expand.Content ??= ItemList.Create(todo.Steps, "子任务", step => Line(step.Text, step.Completed), 280);
        return expand;
    }

    private static Grid Line(string label, bool completed)
    {
        var icon = Glyph(completed ? "\uE73E" : "\uEA3A", 18).Named(completed ? "已完成" : "未完成");
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        if (completed)
        {
            text.TextDecorations = global::Windows.UI.Text.TextDecorations.Strikethrough;
            text.Themed(static value => value.Foreground = Brush("TextFillColorSecondaryBrush"));
        }
        return Columns(12, [Auto, Star], icon, text);
    }
}
