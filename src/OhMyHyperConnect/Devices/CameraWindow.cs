using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class CameraWindow : Window
{
    private readonly MainViewModel _owner;
    private readonly DeviceViewModel _model;
    private readonly MediaPlayerElement _video = new()
    {
        AreTransportControlsEnabled = false, Stretch = Stretch.Uniform, IsHitTestVisible = false, IsTabStop = false
    };
    private readonly ProgressRing _connecting = new() { Width = 36, Height = 36, IsActive = true };
    private readonly ComboBox _resolution = new ComboBox
    {
        Items = { "720p", "1080p" }, SelectedIndex = 0, MinWidth = 92, IsEnabled = false
    }.Named("请求的预览分辨率").Tip("预览分辨率");
    private readonly Button _switch = new() { Content = "切换到前置", IsEnabled = false };
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1) };
    private volatile CameraPlayer? _player;
    private long _started;
    private bool _closing;

    private CameraWindow(MainViewModel owner, DeviceViewModel model)
    {
        _owner = owner;
        _model = model;
        Closed += OnClosed;
    }

    internal static Button CreateButton(MainViewModel owner, DeviceViewModel? model)
    {
        var button = new Button { Content = "打开相机", IsEnabled = model != null };
        if (model == null) return button;
        return button.Bind(ContentControl.ContentProperty, model, nameof(model.CameraAction))
            .Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleCamera))
            .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
            .OnClick((_, _) =>
            {
                if (owner.CurrentDevice != model || !owner.IsSignedIn || owner.IsChangingAccount ||
                    !model.CanToggleCamera) return;
                if (model.Camera == CameraPhase.Idle) Open(owner, model);
                else model.StopCamera();
            });
    }

    private static void Open(MainViewModel owner, DeviceViewModel model)
    {
        CameraWindow? window = null;
        try
        {
            window = new CameraWindow(owner, model);
            window.Start();
        }
        catch (Exception)
        {
            model.CameraFailed("无法打开手机相机窗口，请重试。");
            window?.EndPreview();
        }
    }

    private void Start()
    {
        Title = $"{_model.DeviceName} · 手机相机";
        SystemBackdrop = new MicaBackdrop();
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        var preview = new Grid
        {
            Background = new SolidColorBrush(Colors.Black),
            Children = { _video.Named($"{_model.DeviceName} 的相机画面"), _connecting }
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap }.Centered().Live()
            .Bind(TextBlock.TextProperty, _model, nameof(_model.CameraStatus));
        var stop = new Button().Bind(ContentControl.ContentProperty, _model, nameof(_model.CameraAction))
            .OnClick((_, _) => EndPreview());
        if (!_model.CanSelectCameraResolution) _resolution.Visibility = Visibility.Collapsed;
        _resolution.SelectionChanged += ResolutionChanged;
        _switch.Click += SwitchLens;
        var actions = Inline(8, _resolution, _switch, stop);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var toolbar = Columns(12, [Star, Auto], status, actions);
        toolbar.Padding = new Thickness(16, 12, 16, 12);
        toolbar.RowDefinitions.Add(new RowDefinition { Height = Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = Auto });
        toolbar.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 560;
            Grid.SetColumnSpan(status, narrow ? 2 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0);
            Grid.SetColumn(actions, narrow ? 0 : 1);
            Grid.SetColumnSpan(actions, narrow ? 2 : 1);
            toolbar.RowSpacing = narrow ? 8 : 0;
        };
        var root = Rows([Star, Auto], preview, toolbar);
        root.Loaded += OnLoaded;
        Content = root;

        _owner.PropertyChanged += SelectionChanged;
        _model.PropertyChanged += DeviceChanged;
        _watch.Tick += CheckPlayback;
        Activate();
        if (_closing) return;
        if (!CanPreview || !_model.CanToggleCamera || _model.Camera != CameraPhase.Idle)
        {
            EndPreview();
            return;
        }
        AppWindow.Changed += WindowChanged;
        PreparePlayer(new CameraSelection(CameraLens.Rear));
        _watch.Start();
        _model.StartCamera(ReceiveFrame, selection =>
            _player is { NeedsKeyFrame: true } current && current.Selection == selection);
    }

    private bool CanPreview => _owner.IsSignedIn && !_owner.IsChangingAccount &&
        _owner.CurrentDevice == _model && AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        ((Grid)sender).Loaded -= OnLoaded;
        if (_closing || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var scale = Content.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)(360 * scale);
        presenter.PreferredMinimumHeight = (int)(260 * scale);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = (int)Math.Min(864 * scale, area.Width * 0.9);
        var height = (int)Math.Min(width * 9.0 / 16 + 100 * scale, area.Height * 0.9);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }

    private void PreparePlayer(CameraSelection selection)
    {
        _resolution.IsEnabled = false;
        _switch.IsEnabled = false;
        _connecting.IsActive = true;
        _video.Visibility = Visibility.Collapsed;
        _player?.Stop();
        _player = new CameraPlayer(selection, _video, Rendered, PlaybackFailed);
        _started = Environment.TickCount64;
        _video.Visibility = Visibility.Visible;
    }

    private void ReceiveFrame(CameraSelection selection, CameraFrame frame)
    {
        // 同一镜头换分辨率也会重建流。手机可能回退尺寸，用原请求区分新旧帧。
        var player = _player;
        if (player != null && player.Selection == selection) player.Push(frame);
    }

    private void SwitchLens(object sender, RoutedEventArgs args)
    {
        var current = _model.SelectedCamera;
        var lens = current.Lens == CameraLens.Rear ? CameraLens.Front : CameraLens.Rear;
        ChangePreview(current with { Lens = lens });
    }

    private void ResolutionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_resolution.SelectedIndex is not (0 or 1)) return;
        var resolution = _resolution.SelectedIndex == 1 ? CameraResolution.P1080 : CameraResolution.P720;
        ChangePreview(_model.SelectedCamera with { Resolution = resolution });
    }

    private void ChangePreview(CameraSelection selection)
    {
        if (_closing || _model.Camera != CameraPhase.Playing || selection == _model.SelectedCamera) return;
        if (!CanPreview)
        {
            EndPreview();
            return;
        }
        try
        {
            PreparePlayer(selection);
            _model.SwitchCamera(selection);
        }
        catch (Exception) { _model.CameraFailed("无法切换相机预览设置，请重新打开预览。"); }
    }

    private void Rendered(CameraPlayer player)
    {
        if (_closing || _player != player) return;
        if (!CanPreview)
        {
            EndPreview();
            return;
        }
        _connecting.IsActive = false;
        _switch.Content = player.Selection.Lens == CameraLens.Rear ? "切换到前置" : "切换到后置";
        _switch.IsEnabled = true;
        _resolution.SelectedIndex = player.Selection.Resolution == CameraResolution.P1080 ? 1 : 0;
        _resolution.IsEnabled = _model.CanSelectCameraResolution;
        _model.CameraPlaying(player.Size);
    }

    private void PlaybackFailed(CameraPlayer player)
    {
        if (!_closing && player == _player)
            _model.CameraFailed("Windows 无法播放相机视频，请检查系统的视频解码支持。");
    }

    private void CheckPlayback(object? sender, object args)
    {
        if (_closing) return;
        if (!CanPreview)
        {
            EndPreview();
            return;
        }
        var lastFrame = _player?.LastRendered ?? 0;
        if (lastFrame == 0 && Environment.TickCount64 - _started >= 60_000)
            _model.CameraFailed("等待相机画面超时，请检查手机授权和网络连接。");
        else if (lastFrame != 0 && Environment.TickCount64 - lastFrame >= 15_000)
            _model.CameraFailed("相机画面已中断，请重新打开预览。");
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_closing && !CanPreview) EndPreview();
    }

    private void SelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_closing && args.PropertyName is (nameof(MainViewModel.CurrentDevice) or
            nameof(MainViewModel.IsSignedIn) or nameof(MainViewModel.IsChangingAccount)) && !CanPreview)
            EndPreview();
    }

    private void DeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closing) return;
        if (args.PropertyName == nameof(DeviceViewModel.DeviceName)) Title = $"{_model.DeviceName} · 手机相机";
        if (args.PropertyName == nameof(DeviceViewModel.Camera) &&
            _model.Camera is CameraPhase.Stopping or CameraPhase.Idle)
            EndPreview();
    }

    private void EndPreview()
    {
        if (_closing) return;
        _closing = true;
        _model.StopCamera();
        Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closing = true;
        _watch.Stop();
        _watch.Tick -= CheckPlayback;
        _owner.PropertyChanged -= SelectionChanged;
        _model.PropertyChanged -= DeviceChanged;
        AppWindow.Changed -= WindowChanged;
        _resolution.SelectionChanged -= ResolutionChanged;
        _switch.Click -= SwitchLens;
        _model.StopCamera();
        var player = _player;
        _player = null;
        player?.Stop();
    }
}
