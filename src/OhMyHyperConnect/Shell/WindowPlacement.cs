using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace OhMyHyperConnect.Shell;

/// <summary>主窗口只记住普通窗口的屏幕坐标、尺寸、DPI 和最后一次非最小化状态。</summary>
internal sealed class WindowPlacement(Window owner)
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhMyHyperConnect", "WindowPlacement.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { RespectRequiredConstructorParameters = true };
    private readonly AppWindow _window = owner.AppWindow;
    private readonly nint _handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
    private Placement? _current;
    private Placement? _saved;
    private Task _load = Task.CompletedTask;
    private Task _save = Task.CompletedTask;
    private bool _tracking;
    private bool _closed;

    private sealed record Placement(int X, int Y, int Width, int Height, int Dpi, bool Maximized)
    {
        internal RectInt32 ToRect() => new(X, Y, Width, Height);
    }

    internal Task LoadAsync(CancellationToken token) => _load = ReadAsync(token);

    private async Task ReadAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested || !Path.IsPathFullyQualified(FilePath)) return;
        try
        {
            await using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 1024, FileOptions.Asynchronous);
            if (file.Length is <= 0 or > 1024) return;
            var saved = await JsonSerializer.DeserializeAsync<Placement>(file, JsonOptions, token);
            // 二次启动可能已提前唤起窗口，此时以用户正在操作的窗口为准。
            if (_closed || _tracking || _current != null || token.IsCancellationRequested) return;
            if (saved is { Width: > 0 and <= 65_535, Height: > 0 and <= 65_535, Dpi: >= 96 and <= 960,
                X: >= -1_000_000 and <= 1_000_000, Y: >= -1_000_000 and <= 1_000_000 } &&
                (saved.X != -32_000 || saved.Y != -32_000))
                _current = _saved = saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            // 首次启动、文件损坏或不可读时使用默认布局。
        }
    }

    internal void Show()
    {
        if (_closed || _tracking) return;
        var presenter = _window.Presenter as OverlappedPresenter;
        if (presenter is { State: OverlappedPresenterState.Restored })
        {
            try { RestoreBounds(presenter); }
            catch (Exception error) when (IsWindowError(error))
            {
                // 显示器可能在定位期间拔出。仍然通过系统的显示流程打开主窗口。
            }
        }

        _window.Show();
        // Maximize 会显示窗口。登录后仅启动托盘时，直到用户打开主窗口才走到这里。
        if (_current?.Maximized == true && presenter is { State: OverlappedPresenterState.Restored, IsMaximizable: true })
        {
            try { presenter.Maximize(); }
            catch (Exception error) when (IsWindowError(error)) { }
        }
        Capture();
        _window.Changed += OnChanged;
        _tracking = true;
    }

    internal void Hide()
    {
        StopTracking();
        _window.Hide();
    }

    internal Task CloseAsync()
    {
        _closed = true;
        StopTracking();
        return Task.WhenAll(_load, _save);
    }

    private void StopTracking()
    {
        if (_tracking)
        {
            _tracking = false;
            _window.Changed -= OnChanged;
            Capture();
        }
        if (_current != null) _save = SaveAsync(_save, _current);
    }

    private void RestoreBounds(OverlappedPresenter presenter)
    {
        var display = DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Primary);
        if (_current is { } previous)
        {
            var target = DisplayArea.GetFromRect(previous.ToRect(), DisplayAreaFallback.Nearest);
            if (target.DisplayId.Value != display.DisplayId.Value)
            {
                // 先将 HWND 移入目标屏幕，等系统处理跨屏 DPI 变化后再按实际 DPI 确定最终尺寸。
                display = target;
                _window.MoveAndResize(Fit(previous, WorkArea(display), previous.Dpi).ToRect());
            }
        }
        var area = WorkArea(display);
        var dpi = CurrentDpi(_handle);
        SetMinimum(presenter, area, dpi);
        var bounds = Fit(_current, area, dpi);
        var position = _window.Position;
        var size = _window.Size;
        if (position.X != bounds.X || position.Y != bounds.Y || size.Width != bounds.Width || size.Height != bounds.Height)
            _window.MoveAndResize(bounds.ToRect());
        _current = bounds;
    }

    private void OnChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_tracking && (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)) Capture();
    }

    private void Capture()
    {
        try
        {
            if (!_window.IsVisible || _window.Presenter is not OverlappedPresenter presenter ||
                presenter.State == OverlappedPresenterState.Minimized) return;

            var dpi = CurrentDpi(_handle);
            var maximized = presenter.State == OverlappedPresenterState.Maximized;
            if (maximized || _current?.Dpi != dpi)
            {
                var area = WorkArea(DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Primary));
                SetMinimum(presenter, area, dpi);
                if (maximized)
                {
                    // 最大化后仍可用系统快捷键换屏，保留可还原的普通尺寸。
                    _current = Fit(_current, area, dpi) with { Maximized = true };
                    return;
                }
            }
            var position = _window.Position;
            var size = _window.Size;
            if (size.Width > 0 && size.Height > 0 && (position.X != -32_000 || position.Y != -32_000))
                _current = new Placement(position.X, position.Y, size.Width, size.Height, dpi, false);
        }
        catch (Exception error) when (IsWindowError(error))
        {
            // 显示布局切换期间保留最近一次有效位置。
        }
    }

    internal static bool IsWindowError(Exception error) =>
        error is COMException or ArgumentException or InvalidOperationException;

    // 先移到指针所在屏，再让调用方按该屏的实际 DPI 决定目标尺寸。
    internal static RectInt32 MoveToPointerDisplay(AppWindow window)
    {
        var current = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest);
        if (!GetCursorPos(out var point)) return WorkArea(current);
        var display = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest);
        var area = WorkArea(display);
        if (display.DisplayId.Value != current.DisplayId.Value)
            window.Move(new PointInt32(area.X, area.Y));
        return area;
    }

    internal static RectInt32 WorkArea(DisplayArea display)
    {
        // WorkArea 的偏移相对于显示器，AppWindow.Position 使用虚拟桌面的有符号坐标。
        var origin = display.OuterBounds;
        var area = display.WorkArea;
        if (area.Width <= 0 || area.Height <= 0) throw new InvalidOperationException();
        return new RectInt32(origin.X + area.X, origin.Y + area.Y, area.Width, area.Height);
    }

    private static SizeInt32 MinimumSize(RectInt32 area, int dpi) =>
        new(Math.Min(360 * dpi / 96, area.Width), Math.Min(340 * dpi / 96, area.Height));

    private static void SetMinimum(OverlappedPresenter presenter, RectInt32 area, int dpi)
    {
        var minimum = MinimumSize(area, dpi);
        if (presenter.PreferredMinimumWidth != minimum.Width) presenter.PreferredMinimumWidth = minimum.Width;
        if (presenter.PreferredMinimumHeight != minimum.Height) presenter.PreferredMinimumHeight = minimum.Height;
    }

    private static Placement Fit(Placement? previous, RectInt32 area, int dpi)
    {
        var minimum = MinimumSize(area, dpi);
        double ratio = (double)dpi / (previous?.Dpi ?? 96);
        int width = previous == null ? 1120 * dpi / 96 : (int)Math.Round(previous.Width * ratio);
        int height = previous == null ? 760 * dpi / 96 : (int)Math.Round(previous.Height * ratio);
        width = Math.Clamp(width, minimum.Width, area.Width);
        height = Math.Clamp(height, minimum.Height, area.Height);
        int x = (area.Width - width) / 2;
        int y = (area.Height - height) / 2;
        if (previous != null && previous.X < area.X + area.Width && previous.X + previous.Width > area.X &&
            previous.Y < area.Y + area.Height && previous.Y + previous.Height > area.Y)
        {
            // 只缩放工作区内的偏移，避免把左侧或上方显示器的原点一并缩放。
            x = Math.Clamp((int)Math.Round((previous.X - area.X) * ratio), 0, area.Width - width);
            y = Math.Clamp((int)Math.Round((previous.Y - area.Y) * ratio), 0, area.Height - height);
        }
        return new Placement(area.X + x, area.Y + y, width, height, dpi, previous?.Maximized ?? false);
    }

    private async Task SaveAsync(Task previous, Placement placement)
    {
        // 隐藏、重新打开、退出可能紧接发生。按次序提交，退出时等待最后一次写入。
        await previous;
        if (placement == _saved || !Path.IsPathFullyQualified(FilePath)) return;
        try
        {
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
                var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1024, FileOptions.Asynchronous);
                try
                {
                    await using (file)
                    {
                        await JsonSerializer.SerializeAsync(file, placement, JsonOptions);
                        await file.FlushAsync();
                    }
                    File.Move(temporary, FilePath, overwrite: true);
                }
                catch
                {
                    File.Delete(temporary);
                    throw;
                }
            });
            _saved = placement;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保留上次成功提交的布局，窗口仍可正常隐藏或退出。
        }
    }

    internal static int CurrentDpi(nint handle)
    {
        var dpi = GetDpiForWindow(handle);
        return dpi is >= 96 and <= 960 ? (int)dpi : 96;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 point);
}
