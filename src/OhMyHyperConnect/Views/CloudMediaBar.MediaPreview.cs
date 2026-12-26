using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudMediaBar
{
    internal static async Task<bool> ConfirmBackupAsync(ICloudMediaBackup backup,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entries = backup.Entries;
        var folder = Detail(backup.Folder).Tip(backup.Folder);
        folder.MaxLines = 2;
        folder.TextTrimming = TextTrimming.CharacterEllipsis;
        folder.IsTextSelectionEnabled = true;
        var content = Stack(8, folder);
        AddTotal(CloudMediaPreviewAction.Add, "新增");
        AddTotal(CloudMediaPreviewAction.Skip, "跳过");
        AddTotal(CloudMediaPreviewAction.Rename, "同名冲突，编号另存");
        var unavailable = entries.Count(entry => entry.Action == CloudMediaPreviewAction.Unavailable);
        if (unavailable > 0) AddTotal(CloudMediaPreviewAction.Unavailable, "无法保存");
        var list = ItemList.Create(entries, "预计保存位置和大小", PreviewRow, 240);
        content.Children.Add(list);
        if (entries.Any(entry => entry.Action == CloudMediaPreviewAction.Skip))
            content.Children.Add(Detail("预计跳过的原件会再次核对本机文件和云端权限。文件有变动时会重新保存。"));
        var canSave = unavailable < entries.Count;
        var dialog = new ContentDialog
        {
            Title = $"原件保存预览 · {entries.Count} 项",
            PrimaryButtonText = canSave ? "确认保存" : "",
            CloseButtonText = canSave ? "取消" : "关闭",
            Content = content
        };
        dialog.Opened += (_, _) => list.MaxHeight = Math.Clamp(dialog.XamlRoot.Size.Height - 420, 96, 300);
        var result = await showDialog(dialog, token);
        token.ThrowIfCancellationRequested();
        return canSave && result == ContentDialogResult.Primary;

        void AddTotal(CloudMediaPreviewAction action, string label)
        {
            var items = entries.Where(entry => entry.Action == action).ToArray();
            var size = items.Any(entry => entry.Size == null)
                ? "大小未知" : FileItem.FormatSize(items.Sum(entry => (decimal)entry.Size!.Value));
            content.Children.Add(Columns(12, [Star, Auto], Heading(label), Detail($"{items.Length} 项 · {size}").Centered()));
        }
    }

    private static FrameworkElement PreviewRow(CloudMediaPreviewItem entry)
    {
        var action = entry.Action switch
        {
            CloudMediaPreviewAction.Add => "新增",
            CloudMediaPreviewAction.Skip => "跳过",
            CloudMediaPreviewAction.Rename => "编号另存",
            _ => "无法保存"
        };
        var size = entry.Size is { } bytes ? FileItem.FormatSize(bytes) : "大小未知";
        var path = new TextBlock
        {
            Text = entry.RelativePath, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true
        }.Tip(entry.RelativePath);
        return Stack(2, path, Detail(entry.Error == null ? $"{action} · {size}" : $"{action} · {size} · {entry.Error}"));
    }
}
