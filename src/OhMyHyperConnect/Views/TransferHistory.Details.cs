using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private Expander FullRecord(TransferItemViewModel item)
    {
        var remove = new Button
        {
            Style = Style("SubtleButtonStyle"),
            Content = Glyph("\uE711", 14),
            Visibility = item.IsActive ? Visibility.Collapsed : Visibility.Visible
        }.Named($"移除传输记录，{item.Title}").Tip("移除此条传输记录");
        remove.Click += async (_, _) => await RemoveHistoryAsync(remove, item);
        var row = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Header = Summary(item, remove)
        }.Named($"{item.Title}，{item.Files.Count} 个文件，文件明细");
        row.Expanding += (_, _) =>
        {
            item.DetailsExpanded = true;
            row.Content = Details(item);
        };
        row.Collapsed += (_, _) =>
        {
            item.DetailsExpanded = false;
            row.Content = null;
        };
        row.Loaded += (_, _) =>
        {
            item.PropertyChanged += Changed;
            remove.Visibility = item.IsActive ? Visibility.Collapsed : Visibility.Visible;
            row.IsExpanded = item.DetailsExpanded;
            if (row.IsExpanded) row.Content ??= Details(item);
        };
        row.Unloaded += (_, _) =>
        {
            item.PropertyChanged -= Changed;
            row.Content = null;
        };
        return row;

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (!row.IsLoaded || !string.IsNullOrEmpty(args.PropertyName)) return;
            remove.Visibility = item.IsActive ? Visibility.Collapsed : Visibility.Visible;
            if (row.IsExpanded) row.Content = Details(item);
        }
    }

    private FrameworkElement Details(TransferItemViewModel item)
    {
        var showSize = item.HasFileSizes;
        ListView Manifest() => ItemList.Create(item.Files, "文件清单", file => FileRow(file, showSize), 244);
        if (item.Direction == TransferDirection.Send && item.Failed)
        {
            var details = Stack(6);
            AddSendAgainButton(details, item, chooseDevices: true);
            details.Children.Add(Manifest());
            return details;
        }
        if (!item.Received || item.ReceivedPaths.Count == 0) return Manifest();

        var files = DescribeSavedFiles(item, out var separateManifest);
        if (!separateManifest) return SavedFiles(item, files, 244);

        // 同名、改名或只接收了一部分时，选择和复制都只作用于实际保存的列表。
        return Stack(6, Detail($"文件清单 · {item.Files.Count} 个文件"), Manifest(),
            Detail($"已保存 · {item.ReceivedPaths.Count} 个文件"),
            SavedFiles(item, files, 196));
    }

    internal sealed record SavedFile(string Path, TransferFile? Original, FileSourceStamp? Stamp);

    private static SavedFile[] DescribeSavedFiles(TransferItemViewModel item, out bool separateManifest)
    {
        var receipts = item.ReceivedFiles.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var names = item.SavedByName();
        separateManifest = names == null;
        if (names == null) return [.. item.ReceivedPaths.Select(path => Describe(path, null))];
        return [.. item.Files.Select(file => Describe(names[file.Name], file))];

        SavedFile Describe(string path, TransferFile? original) => receipts.TryGetValue(path, out var receipt)
            ? new SavedFile(path, receipt.Original, receipt.Stamp)
            : new SavedFile(path, original, null);
    }

    private StackPanel SavedFiles(TransferItemViewModel item, SavedFile[] files, double maxHeight)
    {
        var feedback = Detail().Live();
        feedback.Visibility = Visibility.Collapsed;
        var list = ItemList.Create(files, "实际保存的文件", Row, maxHeight);
        const string unverified = "无法核对文件身份，请打开接收文件夹重新选择。";
        if (files.All(file => file.Stamp == null)) return Stack(4, list, Detail(unverified));
        var send = new Button { Content = "重新发送" }.Named("重新发送已保存的文件").Tip("选择设备重新发送");
        send.Click += async (_, _) =>
            await sendFromHistory(new SendRequest(model, item, saved: Selection()));
        if (files.Length == 1) return Stack(4, send, list, feedback);

        list.SelectionMode = ListViewSelectionMode.Multiple;
        var all = new CheckBox { Content = "全选", MinWidth = 0 }.Named("全选已保存的文件").Tip("全选已保存的文件");
        var label = new TextBlock();
        var batch = new Button { Content = label }.Tip("复制文件到剪贴板，可在文件资源管理器中粘贴");
        all.Click += (_, _) =>
        {
            if (list.SelectedItems.Count == files.Length) list.SelectedItems.Clear();
            else list.SelectAll();
        };
        list.SelectionChanged += (_, _) => UpdateSelection();
        batch.Click += async (_, _) => await CopyFilesAsync(item, Selection(), batch, feedback);
        UpdateSelection();
        var actions = Columns(8, [Star, Auto, Auto], all, send, batch);
        var icon = Glyph("\uE724", 16);
        actions.SizeChanged += (_, args) =>
        {
            all.Content = args.NewSize.Width < 250 ? null : "全选";
            send.Content = args.NewSize.Width < 340 ? icon : "重新发送";
        };
        return Stack(4, actions, list, feedback);

        SavedFile[] Selection()
        {
            var selected = list.SelectedItems.Cast<SavedFile>().ToHashSet();
            return selected.Count == 0 ? files : files.Where(selected.Contains).ToArray();
        }

        void UpdateSelection()
        {
            int count = list.SelectedItems.Count;
            all.IsChecked = count == 0 ? false : count == files.Length ? true : null;
            label.Text = count == 0 ? $"复制全部 ({files.Length})" : $"复制所选 ({count})";
            batch.Named(label.Text);
            var description = count == 0 ? $"重新发送全部 {files.Length} 个文件" : $"重新发送所选 {count} 个文件";
            send.Named(description).Tip(description);
        }

        Grid Row(SavedFile saved)
        {
            var name = Path.GetFileName(saved.Path);
            var info = FileRow(saved.Original ?? new TransferFile(name, 0), saved.Original != null, saved.Path);
            var locate = new Button { Style = Style("SubtleButtonStyle"), Content = Glyph("\uE81D", 16) }
                .Named($"在文件资源管理器中选中 {name}").Tip("在文件资源管理器中选中");
            locate.Click += async (_, _) => await SelectFileAsync(item, saved.Path, locate);
            if (saved.Stamp == null) return Columns(4, [Star, Auto], info.Tip(unverified), locate);
            var copy = new Button { Style = Style("SubtleButtonStyle"), Content = Glyph("\uE8C8", 16) }
                .Named($"复制文件 {name}").Tip("复制此文件");
            copy.Click += async (_, _) => await CopyFilesAsync(item, [saved], copy, feedback);
            var rowActions = Inline(0, copy);
            AddCopyImageButton(rowActions, saved,
                image => CopyFilesAsync(item, [saved], image, feedback, asImage: true));
            rowActions.Children.Add(locate);
            return Columns(4, [Star, Auto], info, rowActions);
        }
    }

    private static Grid FileRow(TransferFile file, bool showSize, string? path = null)
    {
        var name = path == null ? file.Name : Path.GetFileName(path);
        var display = new FileItem(file with { Name = name }, path);
        var title = Columns(0, [Star, Auto],
            new TextBlock { Text = display.Name, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = display.Extension });
        title.HorizontalAlignment = HorizontalAlignment.Left;
        var text = Stack(2, title).Centered().Tip(display.Path);
        if (file.Name != name) text.Children.Add(Detail($"原名 {file.Name}"));
        var size = Detail(showSize ? display.SizeText : "").Centered();
        var row = Columns(8, [Star, Auto], text, size).Centered();
        if (path == null || !showSize) return row;
        row.RowDefinitions.Add(new RowDefinition { Height = Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = Auto });
        row.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 220;
            Grid.SetColumnSpan(text, narrow ? 2 : 1);
            Grid.SetColumn(size, narrow ? 0 : 1);
            Grid.SetRow(size, narrow ? 1 : 0);
        };
        return row;
    }
}
