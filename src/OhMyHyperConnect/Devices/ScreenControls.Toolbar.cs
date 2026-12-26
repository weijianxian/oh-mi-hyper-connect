using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenControls
{
    private readonly AppBarButton _audio = Command("\uE74F", "本机播放音量");
    private readonly TextBlock _volumeTitle = new TextBlock { Text = "本机播放音量" }.Live();
    private readonly Slider _volume = new Slider
    {
        Minimum = 0, Maximum = 100, Value = 0, StepFrequency = 1, Width = 136
    }.Named("本机播放音量");
    private double _lastVolume = 50;
    private ScreenAudioFocus? _focus;
    private bool _audioDetected;
    private bool _saving;

    internal AppBarButton FullScreen { get; } = Command("\uE740", "全屏", "F11");
    internal AppBarButton Pin { get; } = Command("\uE718", "窗口置顶", "Ctrl+T");
    internal AppBarButton Capture { get; } = Command("\uE722", "保存画面", "Ctrl+S");
    internal bool IsEditing => _ime.IsEditing || Toolbar.IsOpen || _audio.Flyout?.IsOpen == true;
    internal bool HasAudio => _audio.Visibility == Visibility.Visible;

    private CommandBar CreateToolbar()
    {
        _audio.Visibility = Visibility.Collapsed;
        _audio.Flyout = new Flyout { Content = VolumePanel() };
        var input = Command("\uE92E", "输入文字", "Ctrl+I").OnClick((_, _) => EditText());
        var quieter = KeyButton("\uE993", "降低手机音量", ScreenKey.VolumeDown, "Ctrl+↓");
        var louder = KeyButton("\uE995", "提高手机音量", ScreenKey.VolumeUp, "Ctrl+↑");
        var power = KeyButton("\uE7E8", "手机电源（短按）", ScreenKey.Power, "Ctrl+P");

        // 窄窗口优先把电源和成组的手机音量键移入原生溢出菜单。
        power.DynamicOverflowOrder = 1;
        quieter.DynamicOverflowOrder = louder.DynamicOverflowOrder = 2;
        Pin.DynamicOverflowOrder = 3;
        Capture.DynamicOverflowOrder = 4;
        input.DynamicOverflowOrder = 5;
        return new CommandBar
        {
            Visibility = Visibility.Collapsed,
            Height = ScreenControls.Height,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent),
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Collapsed,
            IsDynamicOverflowEnabled = true,
            PrimaryCommands =
            {
                KeyButton("\uEDD5", "返回", ScreenKey.Back),
                KeyButton("\uEA3A", "主屏幕", ScreenKey.Home),
                KeyButton("\uE739", "最近任务", ScreenKey.RecentApps, "Ctrl+R"),
                input, quieter, louder, power, _audio, Capture, Pin, FullScreen
            }
        }.Named("投屏工具栏");
    }

    private static AppBarButton Command(string glyph, string label, string shortcut = "") => new AppBarButton
    {
        Icon = Glyph(glyph, 16),
        Label = label,
        AllowFocusOnInteraction = false,
        KeyboardAcceleratorTextOverride = shortcut
    }.Named(label).Tip(shortcut.Length == 0 ? label : $"{label} ({shortcut})");

    private AppBarButton KeyButton(string glyph, string label, ScreenKey key, string shortcut = "") =>
        Command(glyph, label, shortcut).OnClick((_, _) => SendKey(key));

    internal void SendKey(ScreenKey key)
    {
        if (key is ScreenKey.Back or ScreenKey.Home or ScreenKey.RecentApps or ScreenKey.Power) _ime.Cancel();
        _send(new ScreenInput.Key(key));
    }

    internal void EditText() => _ime.Focus(manual: true);

    internal void ShowPresentation(bool fullScreen, bool? pinned)
    {
        var label = fullScreen ? "退出全屏" : "全屏";
        FullScreen.Label = label;
        FullScreen.Icon = Glyph(fullScreen ? "\uE73F" : "\uE740", 16);
        FullScreen.Named(label).Tip($"{label} (F11)");

        Pin.IsEnabled = pinned.HasValue;
        var pinLabel = pinned == true ? "取消置顶" : "窗口置顶";
        Pin.Label = pinLabel;
        Pin.Icon = Glyph(pinned == true ? "\uE77A" : "\uE718", 16);
        Pin.Named(pinLabel).Tip(pinned.HasValue ? $"{pinLabel} (Ctrl+T)" : "退出全屏后可调整置顶");
    }

    internal void SetSaving(bool saving)
    {
        _saving = saving;
        UpdateCaptureButton();
    }

    private void UpdateCaptureButton()
    {
        var supported = ScreenCapture.SupportsSize(_width, _height);
        Capture.IsEnabled = supported && !_saving;
        Capture.Tip(!supported ? "画面尺寸过大，无法保存" : _saving ? "正在保存画面…" : "保存画面 (Ctrl+S)");
    }

    private StackPanel VolumePanel()
    {
        var mute = new Button
        {
            Style = Style("SubtleButtonStyle"), Width = 36, Padding = new Thickness(0)
        }.OnClick((_, _) => ToggleMute());
        var percent = new TextBlock { Width = 40, TextAlignment = TextAlignment.Right }.Centered();
        void Refresh()
        {
            var muted = _volume.Value == 0;
            var action = muted ? "取消本机静音" : "本机静音";
            var glyph = muted ? "\uE74F" : "\uE767";
            mute.Content = Glyph(glyph, 16);
            mute.Named(action).Tip($"{action} (Ctrl+M)");
            percent.Text = $"{_volume.Value:0}%";
            UpdateVolume();
        }
        Refresh();
        _volume.ValueChanged += (_, args) =>
        {
            if (args.NewValue > 0) _lastVolume = args.NewValue;
            Refresh();
        };
        return Stack(4, _volumeTitle, Inline(6, mute, _volume, percent));
    }

    internal void ApplyAudioFocus(ScreenAudioFocus focus)
    {
        if (_focus == focus) return;
        // 更换桌面时须重新手动打开声音。同一桌面的焦点变化保留用户选择。
        if (_focus is { } previous && previous.DesktopVersion != focus.DesktopVersion) Mute();
        _focus = focus;
        UpdateVolume();
        UpdateAudioVisibility();
    }

    private void UpdateVolume()
    {
        // 手机只暂时限制输出。滑块始终代表用户的本机选择，包括焦点恢复前手动设为零。
        var volume = _volume.Value;
        var focusMuted = _focus is { Muted: true };
        var output = focusMuted ? 0 : volume / 100;
        _setVolume(output);
        _volumeTitle.Text = focusMuted ? "手机要求静音 · 恢复后音量" : "本机播放音量";
        var label = volume == 0 ? "本机播放已静音" : $"本机播放音量 {volume:0}%";
        if (focusMuted) label = $"手机要求静音，{label}";
        _audio.Icon = Glyph(output == 0 ? "\uE74F" : "\uE767", 16);
        _audio.Named(label).Tip($"{label}，切换本机静音 (Ctrl+M)");
    }

    internal void EnableAudio()
    {
        _audioDetected = true;
        UpdateAudioVisibility();
    }

    private void UpdateAudioVisibility()
    {
        // 先应用早于首帧的静音回报，再允许用户操作。快照在本机生成，无需等待手机响应。
        if (_audioDetected && _focus.HasValue && _audio.IsEnabled) _audio.Visibility = Visibility.Visible;
    }

    internal void EndAudio()
    {
        Mute();
        _audio.Flyout?.Hide();
        _audio.IsEnabled = false;
        _audio.Visibility = Visibility.Collapsed;
    }

    internal void Mute() => _volume.Value = 0;
    internal void ToggleMute() => _volume.Value = _volume.Value == 0 ? _lastVolume : 0;
}
