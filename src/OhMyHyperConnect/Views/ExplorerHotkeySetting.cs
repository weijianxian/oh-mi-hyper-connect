using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class ExplorerHotkeySetting : IDisposable
{
    private const string Label = "资源管理器发送快捷键";
    private const string Description = "选中文件或文件夹后按快捷键，预览并选择接收设备。";
    private const string Conflict = "快捷键已被占用或无法注册，请换一个组合。";
    private readonly ComboBox _choice = new ComboBox
    {
        ItemsSource = ExplorerHotkey.Choices, SelectedIndex = 0, IsEnabled = false, MinWidth = 156
    }.Named(Label);
    private readonly TextBlock _hint = Detail(Description).Live();
    private readonly ExplorerHotkey _hotkey;
    private readonly CancellationToken _lifetime;
    private readonly Func<string[], string?, Task> _show;
    private Task<string[]>? _reading;
    private int _revision;
    private bool _busy;
    private bool _closed;

    internal Border View { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal ExplorerHotkeySetting(nint window, DispatcherQueue dispatcher, CancellationToken lifetime,
        Func<string[], string?, Task> show)
    {
        _lifetime = lifetime;
        _show = show;
        _hotkey = new ExplorerHotkey(window, foreground =>
        {
            var version = _revision;
            dispatcher.TryEnqueue(() => _ = CaptureAsync(foreground, version));
        });
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uE765", 22),
            Stack(3, new TextBlock { Text = Label, TextWrapping = TextWrapping.Wrap }, _hint).Centered(), _choice));
        Pending = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var saved = await Task.Run(ExplorerHotkey.Load);
            if (_closed) return;
            _choice.SelectedIndex = saved;
            if (!_hotkey.TrySet(saved)) _hint.Text = Conflict;
        }
        catch (Exception) { _hint.Text = "无法读取快捷键设置，请重新选择。"; }
        if (_closed) return;
        _choice.SelectionChanged += Change;
        _choice.IsEnabled = true;
    }

    private void Change(object sender, SelectionChangedEventArgs args)
    {
        if (!_choice.IsEnabled || _choice.SelectedIndex < 0 || _closed) return;
        _choice.IsEnabled = false;
        _revision++;
        Pending = SaveAsync(_choice.SelectedIndex);
    }

    private async Task SaveAsync(int next)
    {
        var previous = _hotkey.Current;
        try
        {
            if (!_hotkey.TrySet(next))
            {
                _hint.Text = Conflict;
                return;
            }
            await Task.Run(() => ExplorerHotkey.Save(next));
            _hint.Text = Description;
        }
        catch (Exception)
        {
            if (_closed) return;
            if (!_hotkey.TrySet(previous)) _hotkey.TrySet(0);
            _hint.Text = "快捷键设置保存失败，请检查本机应用数据目录权限。";
        }
        finally
        {
            if (!_closed)
            {
                _choice.SelectedIndex = _hotkey.Current;
                _choice.IsEnabled = true;
            }
        }
    }

    private async Task CaptureAsync(nint foreground, int version)
    {
        if (_busy || _reading is { IsCompleted: false } || !Current() ||
            !ExplorerSelection.IsExplorer(foreground)) return;
        _busy = true;
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            request.CancelAfter(TimeSpan.FromSeconds(10));
            string[] paths = [];
            string? message = null;
            try
            {
                _reading = ExplorerSelection.ReadAsync(foreground, request.Token);
                paths = await _reading.WaitAsync(request.Token);
                if (paths.Length == 0) message = "请先在当前资源管理器标签页中选择文件或文件夹。";
            }
            catch (OperationCanceledException) { message = "读取资源管理器选择超时，请重试。"; }
            catch (FileSelectionException error) { message = error.Message; }
            catch (Exception) { message = "无法读取当前选择，请使用资源管理器的“发送到”菜单。"; }

            if (Current()) await _show(paths, message);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_closed) _hint.Text = "无法打开发送预览，请重新选择文件。";
        }
        finally
        {
            if (_reading?.IsCompleted == true) _reading = null;
            _busy = false;
        }

        bool Current() => !_closed && _choice.IsEnabled && version == _revision &&
            _hotkey.Current != 0 && foreground == ExplorerSelection.GetForegroundWindow();
    }

    public void Dispose()
    {
        _closed = true;
        _choice.SelectionChanged -= Change;
        _hotkey.Dispose();
    }
}
