using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow : Window
{
    private readonly DeviceViewModel _model;
    private readonly DispatcherTimer _firstFrame = new() { Interval = TimeSpan.FromSeconds(60) };
    private ScreenPlayer? _player;
    private bool _closed;
    private bool? _landscape;

    private ScreenWindow(DeviceViewModel model)
    {
        _model = model;
        Closed += OnClosed;
    }

    internal static void Open(DeviceViewModel model)
    {
        ScreenWindow? window = null;
        try
        {
            window = new ScreenWindow(model);
            window.Start();
        }
        catch (Exception)
        {
            model.ScreenFailed("无法打开投屏窗口，请重试。");
            if (window is { _closed: false }) window.Close();
        }
    }

    private void Start()
    {
        Title = $"{_model.DeviceName} · 投屏";
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var video = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Stretch.Uniform }
            .Named($"{_model.DeviceName} 的屏幕");
        var root = new Grid
        {
            Background = new SolidColorBrush(Colors.Black),
            RequestedTheme = ElementTheme.Dark,
            Children = { video, ConnectingView() }
        };
        root.Loaded += OnLoaded;
        Content = root;

        _player = new ScreenPlayer(video, OnPlaying, OnPlaybackFailed);
        _model.PropertyChanged += OnDeviceChanged;
        _firstFrame.Tick += OnTimeout;
        Activate();
        if (_closed) return;
        _firstFrame.Start();
        _model.StartScreen(_player.Push);
    }

    private StackPanel ConnectingView()
    {
        var panel = Stack(16,
            new ProgressRing { Width = 36, Height = 36 }
                .Bind(ProgressRing.IsActiveProperty, _model, nameof(_model.IsScreenConnecting)),
            new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
                .Live().Bind(TextBlock.TextProperty, _model, nameof(_model.ScreenStatus)),
            new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Center }
                .OnClick((_, _) => _model.StopScreen()));
        panel.Margin = new Thickness(24);
        panel.HorizontalAlignment = HorizontalAlignment.Center;
        return panel.Centered().VisibleWhen(_model, nameof(_model.IsScreenConnecting));
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        ((Grid)sender).Loaded -= OnLoaded;
        if (_closed || _landscape.HasValue) return;
        ResizeForScreen(9, 18, center: true);
    }

    private void ResizeForScreen(int videoWidth, int videoHeight, bool center)
    {
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = Content.XamlRoot.RasterizationScale;
        var frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
        var frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        var maxWidth = Math.Min((videoWidth > videoHeight ? 1040 : 460) * scale, area.Width * 0.9 - frameWidth);
        var maxHeight = Math.Min(860 * scale, area.Height * 0.9 - frameHeight);
        var ratio = Math.Min(maxWidth / videoWidth, maxHeight / videoHeight);
        var width = Math.Clamp((int)(videoWidth * ratio) + frameWidth, 1, area.Width);
        var height = Math.Clamp((int)(videoHeight * ratio) + frameHeight, 1, area.Height);
        var x = center ? area.X + (area.Width - width) / 2 : AppWindow.Position.X + (AppWindow.Size.Width - width) / 2;
        var y = center ? area.Y + (area.Height - height) / 2 : AppWindow.Position.Y + (AppWindow.Size.Height - height) / 2;
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(x, area.X, area.X + area.Width - width),
            Math.Clamp(y, area.Y, area.Y + area.Height - height), width, height));
    }

    private void OnPlaying(int width, int height)
    {
        if (_closed) return;
        _firstFrame.Stop();
        _model.ScreenPlaying();
        // 只在首帧和横竖屏切换时调整比例，普通分辨率变化保留用户选择的窗口尺寸。
        if (_landscape == (width > height)) return;
        _landscape = width > height;
        ResizeForScreen(width, height, center: false);
    }

    private void OnTimeout(object? sender, object args)
    {
        if (!_closed && _model.IsScreenConnecting && _player != null)
            _model.ScreenFailed(_player.FirstFrameTimeoutMessage);
    }

    private void OnPlaybackFailed()
    {
        if (!_closed) _model.ScreenFailed("无法播放手机画面，请检查系统的 H.264 解码支持。");
    }

    private void OnDeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closed) return;
        if (args.PropertyName == nameof(DeviceViewModel.DeviceName)) Title = $"{_model.DeviceName} · 投屏";
        if (args.PropertyName == nameof(DeviceViewModel.Screen) &&
            _model.Screen is ScreenPhase.Idle or ScreenPhase.Stopping) Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _firstFrame.Stop();
        _firstFrame.Tick -= OnTimeout;
        _model.PropertyChanged -= OnDeviceChanged;
        _model.StopScreen();
        _player?.Dispose();
        _player = null;
    }
}
