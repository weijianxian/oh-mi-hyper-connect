using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class ItemList
{
    // 小型列表按模型复用视图。增删旁边的项目时，保留已有行的键盘焦点。
    internal static StackPanel Cards<T>(double spacing, INotifyPropertyChanged model, string property,
        Func<IReadOnlyList<T>> items, Func<T, UIElement> render) where T : notnull
    {
        var panel = new StackPanel { Spacing = spacing };
        var views = new Dictionary<T, UIElement>();
        panel.Loaded += (_, _) =>
        {
            model.PropertyChanged += Changed;
            Update();
        };
        panel.Unloaded += (_, _) => model.PropertyChanged -= Changed;
        return panel;

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == property) Update();
        }

        void Update()
        {
            var current = items();
            foreach (var removed in views.Keys.Except(current).ToArray())
            {
                panel.Children.Remove(views[removed]);
                views.Remove(removed);
            }
            for (int i = 0; i < current.Count; i++)
            {
                var item = current[i];
                if (views.TryGetValue(item, out var view))
                {
                    if (panel.Children[i] == view) continue;
                    panel.Children.Remove(view);
                }
                else
                {
                    view = render(item);
                    views.Add(item, view);
                }
                panel.Children.Insert(i, view);
            }
        }
    }

    internal static ListView Files(IReadOnlyList<FileItem> items, string name, double maxHeight) =>
        Create(items, name, Row, maxHeight);

    internal static ListView Create<T>(IReadOnlyList<T> items, string name, Func<T, UIElement> render,
        double maxHeight = double.PositiveInfinity)
    {
        var list = new ListView
        {
            MaxHeight = maxHeight,
            SelectionMode = ListViewSelectionMode.None
        }.Named(name);

        Populate(list, items, render);
        return list;
    }

    internal static void Populate<T>(ListViewBase list, IReadOnlyList<T> items, Func<T, UIElement> render)
    {
        // WinUI 在选择容器后仍会应用默认内容。在内容变更时提供实际视图，回收时清除旧行。
        list.ContainerContentChanging += (_, args) =>
        {
            var container = args.ItemContainer;
            args.Handled = true;
            if (args.InRecycleQueue || args.Item is not T item)
            {
                container.Content = null;
                container.ClearValue(FrameworkElement.DataContextProperty);
                return;
            }
            container.ContentTemplate = null;
            container.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            container.Padding = new Thickness(0, 4, 0, 4);
            container.DataContext = item;
            container.Content = render(item);
        };
        list.ItemsSource = items;
    }

    private static Grid Row(FileItem item)
    {
        var icon = Glyph("\uE8A5", 16).Themed(static glyph => glyph.Foreground = Brush("TextFillColorSecondaryBrush"));
        var name = Columns(0, [Star, Auto],
            new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = item.Extension }).Tip(item.Path).Centered();
        name.HorizontalAlignment = HorizontalAlignment.Left;
        var size = Detail(item.SizeText).Centered();
        if (!item.CanRemove)
        {
            return Columns(10, [Auto, Star, Auto], icon, name, size);
        }

        var remove = new Button
        {
            Command = item.RemoveCommand,
            Style = Style("SubtleButtonStyle"),
            Content = Glyph("\uE711", 12)
        }.Tip("移除").Named(item.RemoveLabel);
        return Columns(10, [Auto, Star, Auto, Auto], icon, name, size, remove);
    }
}
