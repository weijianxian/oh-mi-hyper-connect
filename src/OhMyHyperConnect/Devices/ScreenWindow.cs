using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow : Window
{
    private readonly DeviceViewModel _model;
    private readonly TransferDevice _screenDevice;
    private readonly ScreenControls _controls;
    private readonly DispatcherTimer _firstFrame = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly CancellationTokenSource _lifetime = new();
    // 保留最近两次变化，快速静音再恢复时也要先丢弃旧音频。
    private readonly Channel<ScreenAudioFocus> _audioFocus =
        Channel.CreateBounded<ScreenAudioFocus>(new BoundedChannelOptions(2)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly InfoBar _feedback = new()
    {
        IsClosable = false, IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(12), MaxWidth = 480
    };
    private ScreenPlayer? _player;
    private bool _closed;
    private bool _active;
    private bool? _landscape;

    private ScreenWindow(DeviceViewModel model)
    {
        _model = model;
        _screenDevice = model.Device;
        _controls = new ScreenControls(SendControlInput, volume => _player?.SetVolume(volume));
        _controls.FullScreen.Click += (_, _) => ToggleFullScreen();
        _controls.Pin.Click += (_, _) => TogglePin();
        _controls.Capture.Click += async (_, _) => await SaveFrameAsync();
        _feedbackTimer.Tick += HideFeedback;
        Activated += OnActivated;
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
        var video = new MediaPlayerElement
        {
            AreTransportControlsEnabled = false, Stretch = Stretch.Uniform, IsHitTestVisible = false, IsTabStop = false
        }
            .Named($"{_model.DeviceName} 的屏幕");
        var viewport = new Grid { Children = { video, _controls.Surface, ConnectingView(), _feedback } };
        AddFileCommands();
        var dropTarget = FileDropTarget.CreateArea(viewport, FileTarget, OnFilesDropped);
        var root = Rows([Star, Auto], dropTarget, _controls.Toolbar);
        root.Background = new SolidColorBrush(Colors.Black);
        root.RequestedTheme = ElementTheme.Dark;
        root.Loaded += OnLoaded;
        root.PreviewKeyDown += OnShortcut;
        _controls.Surface.PreviewKeyDown += OnPhoneShortcut;
        Content = root;

        _player = new ScreenPlayer(video, OnPlaying, OnPlaybackFailed, _controls.EnableAudio, OnAudioFailed);
        AppWindow.Changed += OnWindowChanged;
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
        if (_closed) return;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var scale = Content.XamlRoot.RasterizationScale;
            presenter.PreferredMinimumWidth = (int)(288 * scale);
            presenter.PreferredMinimumHeight = (int)(212 * scale);
        }
        UpdatePresentation();
        if (!_landscape.HasValue) ResizeForScreen(9, 18, center: true);
    }

    private void ResizeForScreen(int videoWidth, int videoHeight, bool center)
    {
        if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = Content.XamlRoot.RasterizationScale;
        var frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
        var frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        var controlsHeight = (int)Math.Ceiling(ScreenControls.Height * scale);
        var maxWidth = Math.Min((videoWidth > videoHeight ? 1040 : 460) * scale, area.Width * 0.9 - frameWidth);
        var maxHeight = Math.Max(1, Math.Min(860 * scale, area.Height * 0.9 - frameHeight - controlsHeight));
        var ratio = Math.Min(maxWidth / videoWidth, maxHeight / videoHeight);
        var width = Math.Clamp((int)Math.Max(272 * scale, videoWidth * ratio) + frameWidth, 1, area.Width);
        var height = Math.Clamp((int)(videoHeight * ratio) + frameHeight + controlsHeight, 1, area.Height);
        var x = center ? area.X + (area.Width - width) / 2 : AppWindow.Position.X + (AppWindow.Size.Width - width) / 2;
        var y = center ? area.Y + (area.Height - height) / 2 : AppWindow.Position.Y + (AppWindow.Size.Height - height) / 2;
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(x, area.X, area.X + area.Width - width),
            Math.Clamp(y, area.Y, area.Y + area.Height - height), width, height));
    }

    private void OnPlaying(int width, int height)
    {
        if (_closed) return;
        _firstFrame.Stop();
        if (_model.IsScreenConnecting)
        {
            _model.ScreenPlaying();
            _ = WatchAudioFocusAsync();
            SyncAudioFocus();
        }
        _controls.Show(width, height);
        // 只在首帧和横竖屏切换时调整比例，普通分辨率变化保留用户选择的窗口尺寸。
        if (_landscape == (width > height)) return;
        _landscape = width > height;
        ResizeForScreen(width, height, center: false);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        var active = args.WindowActivationState != WindowActivationState.Deactivated;
        _controls.SetActive(active);
        if (active && !_active && _model.Screen == ScreenPhase.Playing) SyncAudioFocus();
        _active = active;
    }

    private void SyncAudioFocus() => _model.SendScreenInput(new ScreenInput.SyncAudioFocus(_audioFocus.Writer));

    private async Task WatchAudioFocusAsync()
    {
        // 本窗口的 UI 线程负责切换播放器，CAST 读取循环无需等待音频解码器。
        var changes = _audioFocus.Reader;
        await foreach (var focus in changes.ReadAllAsync())
        {
            if (_closed) return;
            if (changes.Completion.IsCompleted) break;
            if (!focus.Muted && changes.TryPeek(out _)) continue;
            _controls.ApplyAudioFocus(focus);
        }
        // 远端结束时先清空本机音频队列，不用等桌面关闭握手完成。
        if (!_closed) _controls.EndAudio();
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

    private void OnAudioFailed()
    {
        if (_closed) return;
        _controls.Mute();
        Notify("无法播放手机声音，请检查本机音频输出和 AAC 解码支持。", InfoBarSeverity.Error);
    }

    private void Notify(string message, InfoBarSeverity severity)
    {
        if (_closed) return;
        _feedbackTimer.Stop();
        _feedback.Severity = severity;
        _feedback.Message = message;
        _feedback.IsOpen = true;
        _feedbackTimer.Start();
    }

    private void HideFeedback(object? sender, object args)
    {
        _feedbackTimer.Stop();
        _feedback.IsOpen = false;
    }

    private void OnDeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closed) return;
        if (args.PropertyName == nameof(DeviceViewModel.Device) && !MatchesScreen(_model.Device))
        {
            Close();
            return;
        }
        if (args.PropertyName == nameof(DeviceViewModel.DeviceName)) Title = $"{_model.DeviceName} · 投屏";
        if (args.PropertyName == nameof(DeviceViewModel.Screen) &&
            _model.Screen is ScreenPhase.Idle or ScreenPhase.Stopping) Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        CancelFileSelection();
        _audioFocus.Writer.TryComplete();
        _lifetime.Cancel();
        _lifetime.Dispose();
        Activated -= OnActivated;
        AppWindow.Changed -= OnWindowChanged;
        if (Content is Grid root) root.PreviewKeyDown -= OnShortcut;
        _controls.Surface.PreviewKeyDown -= OnPhoneShortcut;
        _controls.SetActive(false);
        _feedbackTimer.Stop();
        _feedbackTimer.Tick -= HideFeedback;
        _firstFrame.Stop();
        _firstFrame.Tick -= OnTimeout;
        _model.PropertyChanged -= OnDeviceChanged;
        _model.StopScreen();
        _player?.Dispose();
        _player = null;
    }
}
