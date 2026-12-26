using System.Text;
using System.Threading.Channels;

namespace OhMyHyperConnect.Core.Devices;

public enum ScreenKey
{
    Back, Home, RecentApps, VolumeDown, VolumeUp, Power,
    Up, Down, Left, Right, Enter, Backspace, Delete,
    PageUp, PageDown, MoveHome, MoveEnd, Insert, A, C, V, X, Y, Z
}

[Flags]
public enum ScreenKeyModifiers { None = 0, Shift = 1, Control = 2 }

public enum ScreenPointerButton { Left, Right }

public enum ScreenPointerAction { Press, Drag, Release, ScrollUp, ScrollDown, ScrollLeft, ScrollRight }

/// <summary>手机的媒体静音要求。桌面版本仅在本次投屏内递增，用于丢弃换屏前的本机播放状态。</summary>
public readonly record struct ScreenAudioFocus(int DesktopVersion, bool Muted);

/// <summary>一次按键包含按下和抬起，指针坐标使用已显示的视频像素。</summary>
public abstract record ScreenInput
{
    private ScreenInput() { }

    public sealed record Key(ScreenKey Code) : ScreenInput
    {
        public ScreenKeyModifiers Modifiers { get; init; }
    }

    public sealed record Pointer(ScreenPointerAction Action, ScreenPoint Position, bool? Landscape = null) : ScreenInput
    {
        // 左右键共用 Drag 的合并规则和 Release 的队列预留位。
        public ScreenPointerButton Button { get; init; } = ScreenPointerButton.Left;
    }

    public sealed record Text(string Value) : ScreenInput
    {
        public const int MaxLength = 4096;
    }

    /// <summary>向当前投屏窗口交付已有的媒体焦点快照，并请求手机重发状态。</summary>
    public sealed record SyncAudioFocus(ChannelWriter<ScreenAudioFocus> Updates) : ScreenInput;
}

public readonly record struct ScreenPoint(int X, int Y)
{
    /// <summary>与播放器的等比居中布局一致。起点忽略黑边，已捕获的拖动在边缘截断。</summary>
    public static ScreenPoint? Map(double x, double y, double viewWidth, double viewHeight,
        int videoWidth, int videoHeight, bool captured)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) ||
            ScreenViewport.Fit(viewWidth, viewHeight, videoWidth, videoHeight) is not { } frame)
            return null;

        var localX = x - frame.Left;
        var localY = y - frame.Top;
        if (!captured && (localX < 0 || localY < 0 || localX >= frame.Width || localY >= frame.Height)) return null;
        return new ScreenPoint(
            (int)Math.Clamp(Math.Round(localX / frame.Scale), 0, videoWidth - 1),
            (int)Math.Clamp(Math.Round(localY / frame.Scale), 0, videoHeight - 1));
    }
}

/// <summary>指针命中与输入法定位共用的等比居中画面，单位为窗口逻辑像素。</summary>
public readonly record struct ScreenViewport(double Left, double Top, double Width, double Height, double Scale)
{
    public static ScreenViewport? Fit(double viewWidth, double viewHeight, int videoWidth, int videoHeight)
    {
        if (videoWidth <= 0 || videoHeight <= 0 || viewWidth <= 0 || viewHeight <= 0 ||
            !double.IsFinite(viewWidth) || !double.IsFinite(viewHeight))
            return null;

        var scale = Math.Min(viewWidth / videoWidth, viewHeight / videoHeight);
        var width = videoWidth * scale;
        var height = videoHeight * scale;
        return new ScreenViewport((viewWidth - width) / 2, (viewHeight - height) / 2, width, height, scale);
    }

    public (double X, double Y) Project(double relativeX, double relativeY) =>
        (Left + relativeX * Width, Top + relativeY * Height);
}

/// <summary>按轴累计 Windows 滚轮增量。每个完整刻度对应一个幅度为 1 的 CAST 动作。</summary>
public sealed class ScreenWheel
{
    private const int DeltaPerStep = 120;
    private const int MaxStepsPerEvent = 8;
    private int _vertical;
    private int _horizontal;

    public (ScreenPointerAction Action, int Steps) Accumulate(int delta, bool horizontal, bool shift)
    {
        // 原生水平滚轮向右为正。Shift 将竖轮的向上转换成向左，向下转换成向右。
        var sideways = horizontal || shift;
        var amount = shift && !horizontal ? -(long)delta : (long)delta;
        amount += sideways ? _horizontal : _vertical;
        var remainder = (int)(amount % DeltaPerStep);
        if (sideways) _horizontal = remainder;
        else _vertical = remainder;

        var action = sideways
            ? (amount > 0 ? ScreenPointerAction.ScrollRight : ScreenPointerAction.ScrollLeft)
            : (amount > 0 ? ScreenPointerAction.ScrollUp : ScreenPointerAction.ScrollDown);
        // 超出上限的整步直接丢弃，避免下一次滚动重放积压的动作。
        return (action, (int)Math.Min(MaxStepsPerEvent, Math.Abs(amount) / DeltaPerStep));
    }

    public void Reset() => _vertical = _horizontal = 0;
}

/// <summary>同一次编辑的组合结束和文字变化共用一次提交。只记录状态，不缓存草稿。</summary>
public sealed class ScreenTextComposition
{
    private enum Phase { Idle, Typing, Composing, Finishing }
    private Phase _phase;

    public bool OwnsKeys => _phase is Phase.Composing or Phase.Finishing;
    public bool CanCommit => _phase is Phase.Typing or Phase.Finishing;

    public void Begin() => _phase = Phase.Composing;

    public void Changed()
    {
        if (_phase == Phase.Idle) _phase = Phase.Typing;
    }

    public void End()
    {
        if (_phase == Phase.Composing) _phase = Phase.Finishing;
    }

    public void Cancel() => _phase = Phase.Idle;

    public ScreenInput.Text? Take(string value)
    {
        if (!CanCommit) return null;
        // 等待同一个字符的低代理项，避免半个 UTF-16 代理对进入协议。
        if (_phase == Phase.Typing && value.Length is > 0 and < ScreenInput.Text.MaxLength &&
            char.IsHighSurrogate(value[^1])) return null;
        Cancel();
        if (value.Length is 0 or > ScreenInput.Text.MaxLength) return null;
        for (var index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune) || Rune.IsControl(rune)) return null;
            index += rune.Utf16SequenceLength;
        }
        return new ScreenInput.Text(value);
    }
}
