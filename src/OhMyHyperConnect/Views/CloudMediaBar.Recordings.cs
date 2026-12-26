using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudMediaBar
{
    private readonly Flyout _totals = new();
    private readonly Button _statistics = new Button
    {
        Content = Glyph("\uE9D2", 16), Style = Style("SubtleButtonStyle")
    }.Named("录音统计").Tip("录音统计");

    private void ShowRecordingTotals()
    {
        if (_list == null || _model.Service != CloudService.Recordings) return;
        var items = _list.Items.OfType<CloudServiceItem>().ToArray();
        var query = Filter.Query;
        var months = items.GroupBy(item => query.TimeOf(item)?.LocalDateTime.ToString("yyyy-MM"))
            .OrderByDescending(group => group.Key, StringComparer.Ordinal)
            .Select(group => (Month: group.Key ?? "日期未知", Summary: Totals(group.ToArray())))
            .ToArray();
        var groups = ItemList.Create(months, "各月录音统计",
            row => Stack(2, new TextBlock { Text = row.Month }, Detail(row.Summary)),
            Math.Clamp(View.XamlRoot.Size.Height - 288, 96, 320));
        var heading = _model.MediaSearch == null ? "本页录音" : "查找结果";
        if (query.IsFiltered) heading += "（已筛选）";
        var content = Stack(8, Heading(heading), Detail(Totals(items)),
            Heading(query.UseCloudTime ? "按云端修改月份" : "按月份 · 录制时间优先"), groups);
        var panel = Page(content);
        panel.Width = Math.Clamp(View.XamlRoot.Size.Width - 96, 206, 324);
        panel.MaxHeight = Math.Clamp(View.XamlRoot.Size.Height - 96, 128, 500);
        panel.Padding = new Microsoft.UI.Xaml.Thickness(0, 0, 8, 0);
        _totals.Content = panel;
    }

    private static string Totals(CloudServiceItem[] items)
    {
        var size = FileItem.FormatSize(items.Sum(item => (decimal)(item.Size ?? 0)));
        var summary = $"{items.Length} 条 · {size}";
        var known = items.Where(item => item.Recording?.DurationSeconds != null).ToArray();
        if (known.Length == 0) return summary;
        var seconds = known.Sum(item => (decimal)item.Recording!.DurationSeconds!.Value);
        var estimate = known.Any(item => item.Recording!.IsDurationEstimated) ? "约 " : "";
        var duration = $"{decimal.Truncate(seconds / 3600)}:{decimal.Truncate(seconds / 60) % 60:00}:{seconds % 60:00}";
        var scope = known.Length == items.Length ? "" : $"{known.Length} 条已知时长合计 ";
        return $"{summary} · {scope}{estimate}{duration}";
    }
}
