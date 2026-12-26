using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private readonly InfoBar _removalFeedback = new() { IsTabStop = true };
    private CancellationTokenSource? _removal;

    private void CancelRemoval()
    {
        _removal?.Cancel();
        _removalFeedback.IsOpen = false;
    }

    private async Task RemoveHistoryAsync(Button button, TransferItemViewModel? item)
    {
        if (_removal != null || lifetime.IsCancellationRequested || !model.IsSignedIn || model.IsChangingAccount) return;
        if (item != null && (item.IsActive || !model.IsCurrentTransfer(item))) return;

        // 在等待弹层前冻结用户看到的终态行。此后完成或新建的任务不在本次确认范围内。
        TransferItemViewModel[] targets = item == null
            ? model.Transfers.Where(record => !record.IsActive).ToArray() : [item];
        if (targets.Length == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _removal = request;
        _removalFeedback.IsOpen = false;
        try
        {
            var dialog = RemovalDialog(item, targets.Length);
            if (await showDialog(dialog, request.Token) != ContentDialogResult.Primary ||
                request.IsCancellationRequested) return;
            int count = model.RemoveFinishedTransfers(targets);
            if (request.IsCancellationRequested) return;
            _removalFeedback.Severity = count == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            _removalFeedback.Message = count == 0 ? "传输记录已变化，请重新选择。" : $"已移除 {count} 条传输记录。";
            _removalFeedback.IsOpen = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (request.IsCancellationRequested) return;
            _removalFeedback.Severity = InfoBarSeverity.Error;
            _removalFeedback.Message = "无法移除传输记录，请重试。";
            _removalFeedback.IsOpen = true;
        }
        finally
        {
            _removal = null;
            if (!request.IsCancellationRequested)
            {
                if (_removalFeedback.IsOpen) _removalFeedback.Focus(FocusState.Programmatic);
                else if (button.IsLoaded) button.Focus(FocusState.Programmatic);
            }
        }
    }

    private static ContentDialog RemovalDialog(TransferItemViewModel? item, int count)
    {
        var content = Stack(8);
        if (item == null)
            content.Children.Add(Detail("确认期间结束的传输记录会保留。"));
        else
        {
            content.Children.Add(Heading(item.Title));
            content.Children.Add(new TextBlock
            {
                Text = item.FileDescription, TextWrapping = TextWrapping.Wrap,
                MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
            }.Tip(item.FileDescription));
            content.Children.Add(Detail(string.IsNullOrEmpty(item.Timing) ? item.Status : $"{item.Status} · {item.Timing}"));
        }
        content.Children.Add(new TextBlock
        {
            Text = "关联的重发信息将一并移除。本地文件和进行中的传输都会保留。",
            TextWrapping = TextWrapping.Wrap
        });
        return new ContentDialog
        {
            Title = item == null ? $"清空本次登录的 {count} 条已结束记录？" : "移除这条传输记录？",
            Content = content,
            PrimaryButtonText = item == null ? "清空记录" : "移除记录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
    }
}
