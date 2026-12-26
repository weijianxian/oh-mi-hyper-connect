using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Diagnostics;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DiagnosticsSetting
{
    private const string Description = "将版本、系统架构、各项连接状态和任务数量保存为 JSON 文件。";
    private const string Cancelled = "已取消导出。";
    private readonly MainViewModel _model;
    private readonly WindowId _windowId;
    private readonly CancellationToken _lifetime;
    private readonly CloudViewModel _cloud;
    private readonly SemaphoreSlim _dialogGate;
    private readonly Button _export = new() { Content = "导出诊断信息" };
    private readonly TextBlock _feedback = Detail().Live();

    internal Border View { get; }
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    internal DiagnosticsSetting(MainViewModel model, WindowId windowId, CancellationToken lifetime,
        CloudViewModel cloud, SemaphoreSlim dialogGate)
    {
        _model = model;
        _windowId = windowId;
        _lifetime = lifetime;
        _cloud = cloud;
        _dialogGate = dialogGate;
        _feedback.Visibility = Visibility.Collapsed;
        AutomationProperties.SetHelpText(_export, Description);
        View = Card(Columns(16, [Auto, Star], Glyph("\uE9D9", 22),
            Stack(8, Stack(3, new TextBlock { Text = "故障诊断", TextWrapping = TextWrapping.Wrap },
                Detail(Description)), _export.OnClick(Export), _feedback)));
    }

    private void Export(object sender, RoutedEventArgs args)
    {
        if (_lifetime.IsCancellationRequested || !PendingSave.IsCompleted || !_export.IsEnabled) return;
        _export.IsEnabled = false;
        _feedback.Visibility = Visibility.Collapsed;
        PendingSave = ExportAsync();
    }

    private async Task ExportAsync()
    {
        var failure = "无法生成诊断信息，请重试。";
        string result;
        try
        {
            var report = DiagnosticsReport.Capture(_model, _cloud);
            failure = "无法打开保存窗口，请重试。";
            var path = await PickPathAsync();
            _lifetime.ThrowIfCancellationRequested();
            if (path == null) result = Cancelled;
            else
            {
                failure = "导出失败，请检查保存位置的写入权限和可用空间后重试。";
                ShowFeedback("正在导出…");
                await Task.Run(() => report.SaveAsync(path, _lifetime), _lifetime);
                result = "诊断信息已保存。";
            }
        }
        catch (OperationCanceledException) { result = Cancelled; }
        catch (InvalidDataException) { result = "请选择本机磁盘上的文件夹，并使用有效的 .json 文件名。"; }
        catch (Exception) { result = failure; }

        if (_lifetime.IsCancellationRequested) return;
        _export.IsEnabled = true;
        ShowFeedback(result);
        if (View.IsLoaded && _dialogGate.CurrentCount != 0) _export.Focus(FocusState.Programmatic);
    }

    private async Task<string?> PickPathAsync()
    {
        await _dialogGate.WaitAsync(_lifetime);
        try
        {
            // 在原生窗口可能重入消息循环前，先让宿主取得 PendingSave。
            await Task.Yield();
            _lifetime.ThrowIfCancellationRequested();
            var picker = new FileSavePicker(_windowId)
            {
                Title = "导出诊断信息",
                SuggestedFileName = "OhMyHyperConnect-诊断信息",
                DefaultFileExtension = ".json",
                ShowOverwritePrompt = true
            };
            picker.FileTypeChoices.Add("JSON 文件", [".json"]);
            var file = await picker.PickSaveFileAsync().AsTask(_lifetime);
            return file?.Path;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private void ShowFeedback(string message)
    {
        _feedback.Visibility = Visibility.Visible;
        _feedback.Text = message;
    }
}
