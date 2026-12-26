using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Shell;

internal sealed partial class RecipientWindow : Window
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ContentControl _preview = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Content = Detail("选择接收设备后预览文件。")
    };
    private readonly Button _send = new()
    {
        Content = "发送", IsEnabled = false, Style = Style("AccentButtonStyle"),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    internal RecipientWindow() => Closed += (_, _) => _closed.TrySetResult();

    internal async Task ShowAsync(string title, StackPanel devices, Action opened, Action confirm, CancellationToken token)
    {
        try
        {
            Title = title;
            SystemBackdrop = new MicaBackdrop();
            if (AppWindowTitleBar.IsCustomizationSupported())
                AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
            AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

            var recipients = new ScrollViewer
            {
                Content = devices, MaxHeight = 156, HorizontalContentAlignment = HorizontalAlignment.Stretch
            }.Named("接收设备");
            var body = Page(Stack(16, Stack(6, Heading("接收设备"), recipients), _preview));
            body.Padding = new Thickness(20, 16, 20, 12);
            var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Stretch }
                .OnClick((_, _) => CloseIfOpen());
            var actions = Columns(8, [Star, Star], _send, cancel);
            actions.Padding = new Thickness(20, 12, 20, 16);
            var root = Rows([Star, Auto], body, actions);
            root.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Escape) return;
                args.Handled = true;
                CloseIfOpen();
            };
            _send.Click += (_, _) =>
            {
                if (_closed.Task.IsCompleted || token.IsCancellationRequested || !_send.IsEnabled) return;
                // 在销毁原生窗口之前冻结用户勾选的目标。
                confirm();
                Close();
            };
            Content = root;
            PlaceWindow();
            var dispatcher = DispatcherQueue;
            using var cancellation = token.Register(() => dispatcher.TryEnqueue(CloseIfOpen));
            token.ThrowIfCancellationRequested();
            Activate();
            if (!_closed.Task.IsCompleted && !token.IsCancellationRequested) opened();
            await _closed.Task;
        }
        finally
        {
            CloseIfOpen();
        }
    }

    internal void ShowPreview(UIElement content)
    {
        if (!_closed.Task.IsCompleted) _preview.Content = content;
    }

    internal void UpdateSelection(int count, bool canSend)
    {
        if (_closed.Task.IsCompleted) return;
        _send.Content = count > 0 ? $"发送到 {count} 台设备" : "发送";
        _send.IsEnabled = canSend;
    }

    private void CloseIfOpen()
    {
        if (!_closed.Task.IsCompleted) Close();
    }

    private void PlaceWindow()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var area = WindowPlacement.MoveToPointerDisplay(AppWindow);
        var scale = WindowPlacement.CurrentDpi(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        var width = (int)Math.Min(520 * scale, area.Width * 0.9);
        var height = (int)Math.Min(560 * scale, area.Height * 0.9);
        presenter.PreferredMinimumWidth = Math.Min(width, (int)(340 * scale));
        presenter.PreferredMinimumHeight = Math.Min(height, (int)(300 * scale));
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }
}
