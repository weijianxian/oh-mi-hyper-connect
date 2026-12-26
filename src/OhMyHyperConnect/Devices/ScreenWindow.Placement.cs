using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;
using OhMyHyperConnect.Shell;
using Windows.Graphics;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow
{
    private readonly Action<string, ScreenWindowPlacement>? _rememberPlacement;
    private readonly DispatcherTimer _placementTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private ScreenWindowPlacement _placement;
    private InputNonClientPointerSource? _windowInput;
    private DisplayAreaWatcher? _displayWatcher;
    private nint _windowHandle;
    private SizeInt32 _videoSize;
    private bool? _placedLandscape;
    private bool _moving;
    private bool _placing;
    private bool _displayChanged;

    // 系统贴靠的窗口也可能处于 Restored，由系统管理这段时间的大小和位置。
    private OverlappedPresenter? NormalPresenter =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } presenter &&
        !IsWindowArranged(_windowHandle) ? presenter : null;

    private void StartPlacement()
    {
        _windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _placementTimer.Tick += OnPlacementTimer;
        AppWindow.Closing += OnWindowClosing;
        try
        {
            _windowInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            _windowInput.ExitedMoveSize += MoveFinished;
            _windowInput.EnteredMoveSize += MoveStarted;
            _windowInput.WindowRectChanging += ConstrainResize;
            _displayWatcher = DisplayArea.CreateWatcher();
            _displayWatcher.Removed += DisplayChanged;
            _displayWatcher.Updated += DisplayChanged;
            _displayWatcher.Start();
        }
        catch (Exception error) when (WindowPlacement.IsWindowError(error))
        {
            // 无法监听交互或屏幕变化时，仍可在 AppWindow.Changed 稳定后调整。
        }
        ApplyPlacement();
    }

    private void StopPlacement()
    {
        if (_windowHandle == 0) return;
        _placementTimer.Stop();
        _placementTimer.Tick -= OnPlacementTimer;
        AppWindow.Closing -= OnWindowClosing;
        if (_windowInput != null)
        {
            _windowInput.EnteredMoveSize -= MoveStarted;
            _windowInput.WindowRectChanging -= ConstrainResize;
            _windowInput.ExitedMoveSize -= MoveFinished;
            _windowInput = null;
        }
        if (_displayWatcher != null)
        {
            _displayWatcher.Removed -= DisplayChanged;
            _displayWatcher.Updated -= DisplayChanged;
            try
            {
                if (_displayWatcher.Status is DisplayAreaWatcherStatus.Started or DisplayAreaWatcherStatus.EnumerationCompleted)
                    _displayWatcher.Stop();
            }
            catch (Exception error) when (WindowPlacement.IsWindowError(error)) { }
            _displayWatcher = null;
        }
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args) => RememberPlacement();

    private void SetVideoSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (_videoSize.Width == width && _videoSize.Height == height)) return;
        var first = _videoSize.Width == 0;
        var changing = _placedLandscape != (width > height);
        if (!first && changing) RememberPlacement();
        _videoSize = new SizeInt32(width, height);
        DiagnosticLog.Info("Playback", $"Video size={width}x{height} changing={changing} moving={_moving}");
        if (first || changing) ApplyPlacement();
        else QueuePlacement();
    }

    private void MoveStarted(InputNonClientPointerSource sender, EnteredMoveSizeEventArgs args)
    {
        _moving = true;
        _displayChanged = false;
        _placementTimer.Stop();
    }

    private void MoveFinished(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args)
    {
        _moving = false;
        if (!_closed && _placedLandscape != (_videoSize.Width > _videoSize.Height)) RememberPlacement();
        QueuePlacement();
    }

    private void ConstrainResize(InputNonClientPointerSource sender, WindowRectChangingEventArgs args)
    {
        if (_closed || !_moving || _placing || !args.AllowRectChange || args.MoveSizeOperation == MoveSizeOperation.Move ||
            _lockAspectRatio.IsChecked != true || _placedLandscape != (_videoSize.Width > _videoSize.Height)) return;
        try
        {
            if (NormalPresenter == null) return;
            var bounds = args.NewWindowRect;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            // 在系统应用窗口矩形前修正，避免拖动期间反复 MoveAndResize。
            args.NewWindowRect = MeasureWindow().Fit(bounds, args.MoveSizeOperation);
        }
        catch (Exception error) when (WindowPlacement.IsWindowError(error))
        {
            // 跨屏切换时边框和工作区可能暂不可用，拖动结束后按实际尺寸复核。
        }
    }

    private void DisplayChanged(DisplayAreaWatcher sender, DisplayArea display) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _moving) return;
        _displayChanged = true;
        QueuePlacement();
    });

    private void QueuePlacement()
    {
        if (_closed || _moving || _placing || _windowHandle == 0 || _videoSize.Width == 0) return;
        _placementTimer.Stop();
        _placementTimer.Start();
    }

    private void OnPlacementTimer(object? sender, object args) => ApplyPlacement();

    private ScreenGeometry MeasureWindow()
    {
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
        var dpi = WindowPlacement.CurrentDpi(_windowHandle);
        var size = AppWindow.Size;
        var client = AppWindow.ClientSize;
        var toolbar = (int)Math.Ceiling(ScreenControls.Height * dpi / 96.0);
        var aspect = _lockAspectRatio.IsChecked == true && _videoSize.Height > 0
            ? (double)_videoSize.Width / _videoSize.Height : 0;
        return new ScreenGeometry(WindowPlacement.WorkArea(display), dpi, Math.Max(0, size.Width - client.Width),
            Math.Max(0, size.Height - client.Height) + toolbar, aspect);
    }

    private void ApplyPlacement()
    {
        if (_closed || _moving || _placing || _windowHandle == 0) return;
        _placementTimer.Stop();
        _placing = true;
        try
        {
            // 首次显示前定位连接窗口，避免先在默认显示器闪现。
            var connecting = _videoSize.Width == 0;
            if (!connecting && !AppWindow.IsVisible) return;
            var presenter = NormalPresenter;
            _lockAspectRatio.IsEnabled = presenter != null && !connecting;
            if (presenter == null)
            {
                if (!connecting && _placedLandscape != (_videoSize.Width > _videoSize.Height))
                    DiagnosticLog.Info("Playback", $"Resize deferred presenter={AppWindow.Presenter.Kind} arranged={IsWindowArranged(_windowHandle)}");
                _lockAspectRatio.IsChecked = _placement.LockAspectRatio;
                return;
            }

            // 连接界面可借用上次的窗口，但只有实际显示过的画面才拥有对应方向的位置。
            var landscape = connecting ? _placement.LastLandscape : _videoSize.Width > _videoSize.Height;
            var changing = _placedLandscape != landscape;
            var saved = landscape ? _placement.Landscape : _placement.Portrait;
            if (changing && saved is { } previous) MoveToDisplay(previous);
            var geometry = MeasureWindow();
            if (presenter.PreferredMinimumWidth != geometry.MinimumWidth)
                presenter.PreferredMinimumWidth = geometry.MinimumWidth;
            if (presenter.PreferredMinimumHeight != geometry.MinimumHeight)
                presenter.PreferredMinimumHeight = geometry.MinimumHeight;

            var position = AppWindow.Position;
            var size = AppWindow.Size;
            var bounds = new RectInt32(position.X, position.Y, size.Width, size.Height);
            if (saved is { } remembered && (changing || (_displayChanged && !geometry.SameDisplayArea(remembered))))
                bounds = geometry.Restore(remembered);
            else if (changing && _placedLandscape == null)
                bounds = geometry.Initial(bounds, _videoSize);

            // 首次转向按原视口面积换算。旧版本可能把竖向尺寸记在横屏下，恢复时一并校正。
            var rotating = changing && !connecting && (saved == null && _placedLandscape.HasValue ||
                !geometry.MatchesOrientation(bounds, landscape));
            if (rotating) geometry = geometry with { LockedAspect = (double)_videoSize.Width / _videoSize.Height };
            bounds = geometry.Fit(bounds, rotating: rotating, previous: changing ? null : saved);
            if (position.X != bounds.X || position.Y != bounds.Y || size.Width != bounds.Width || size.Height != bounds.Height)
                AppWindow.MoveAndResize(bounds);
            _displayChanged = false;
            if (connecting) return;
            if (changing)
            {
                var actual = AppWindow.Size;
                DiagnosticLog.Info("Playback", $"Resize landscape={landscape} saved={saved.HasValue} from={size.Width}x{size.Height} target={bounds.Width}x{bounds.Height} actual={actual.Width}x{actual.Height}");
            }
            _placedLandscape = landscape;
            RememberPlacement();
        }
        catch (Exception error) when (WindowPlacement.IsWindowError(error))
        {
            DiagnosticLog.Warning("Playback", $"Resize {error.GetType().Name} hr=0x{error.HResult:X8}");
            if (_lockAspectRatio.IsChecked != _placement.LockAspectRatio)
            {
                _lockAspectRatio.IsChecked = _placement.LockAspectRatio;
                Notify("无法调整窗口比例，请还原窗口后重试。", InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _placing = false;
        }
    }

    private void MoveToDisplay(ScreenWindowBounds saved)
    {
        var display = DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height),
            DisplayAreaFallback.Nearest);
        if (display.DisplayId.Value == DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).DisplayId.Value)
            return;
        // 先让系统为目标屏幕切换 DPI，再读取实际非客户区并完成定位。
        var target = new ScreenGeometry(WindowPlacement.WorkArea(display), saved.Dpi, 0, 0, 0);
        AppWindow.MoveAndResize(target.Restore(saved));
    }

    private void RememberPlacement()
    {
        if (_closed || _moving || _placedLandscape is not bool landscape || !MatchesScreen(_model.Device)) return;
        try
        {
            if (!AppWindow.IsVisible || NormalPresenter == null) return;
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            var area = WindowPlacement.WorkArea(DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest));
            var bounds = new ScreenWindowBounds(position.X, position.Y, size.Width, size.Height,
                WindowPlacement.CurrentDpi(_windowHandle), area.X, area.Y, area.Width, area.Height);
            if (!bounds.IsValid()) return;
            SavePlacement(_placement with
            {
                LockAspectRatio = _lockAspectRatio.IsChecked == true,
                LastLandscape = landscape,
                Landscape = landscape ? bounds : _placement.Landscape,
                Portrait = landscape ? _placement.Portrait : bounds
            });
        }
        catch (Exception error) when (WindowPlacement.IsWindowError(error))
        {
            // 正在销毁窗口或拔出显示器时保留上一次有效布局。
        }
    }

    private void SavePlacement(ScreenWindowPlacement next)
    {
        if (_closed || next == _placement) return;
        _placement = next;
        // 宿主在创建投屏时绑定账号会话，按稳定身份合并到其串行保存队列。
        try { _rememberPlacement?.Invoke(_screenDevice.StableId, _placement); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            Notify("投屏设置保存失败。", InfoBarSeverity.Warning);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowArranged(nint window);
}
