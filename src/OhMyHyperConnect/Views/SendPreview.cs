using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class SendPreview
{
    internal static async Task<string[]> PickPathsAsync(WindowId window, string deviceName, bool folder,
        bool sendImmediately, CancellationToken token)
    {
        if (folder)
        {
            var picker = new FolderPicker(window)
            {
                Title = $"选择要发送到 {deviceName} 的文件夹",
                CommitButtonText = sendImmediately ? "预览文件" : "添加文件夹"
            };
            var result = await picker.PickSingleFolderAsync().AsTask(token);
            return result == null ? [] : [result.Path];
        }

        var files = new FileOpenPicker(window)
        {
            Title = $"发送到 {deviceName}",
            CommitButtonText = sendImmediately ? "发送" : "添加"
        };
        var results = await files.PickMultipleFilesAsync().AsTask(token);
        if (results == null) return [];
        if (results.Count > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
        return results.Select(file => file.Path).ToArray();
    }

    internal static ContentDialog Confirmation(string deviceName, FileSelection selection) => new()
    {
        Title = new TextBlock
        {
            Text = $"发送到 {deviceName}？", TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
        }.Tip(deviceName),
        Content = Create(selection.Files, FileSelection.Describe(selection.Files) + selection.Skipped, 240),
        PrimaryButtonText = "发送",
        CloseButtonText = "取消",
        DefaultButton = ContentDialogButton.Close
    };

    internal static StackPanel Create(IReadOnlyList<FileItem> files, string description, double maxHeight)
    {
        var preview = Stack(6, Heading(FileItem.Summary(files)));
        if (description.Length > 0) preview.Children.Add(Detail(description));
        var items = files.Select(file => file.CanRemove
            ? new FileItem(new TransferFile(file.FileName, file.Size), file.Path) : file).ToArray();
        preview.Children.Add(ItemList.Files(items, "本次发送的文件", maxHeight));
        return preview;
    }
}
