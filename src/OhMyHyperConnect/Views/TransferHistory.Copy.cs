using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private CancellationTokenSource? _fileCopy;

    // 通知可能在投递很久后才被点击。清单和路径随原行存活，系统回调只保留弱引用。
    internal sealed class Record(MainViewModel owner, TransferItemViewModel item)
    {
        private readonly WeakReference<TransferItemViewModel> _item = new(item);
        private readonly Guid _id = item.Id;
        private readonly WeakReference<string> _deviceId = new(item.DeviceId);
        private readonly TransferDirection _direction = item.Direction;
        private readonly TransferPhase _phase = item.Phase;
        private readonly WeakReference<string>? _destination = item.Destination is { } path ? new(path) : null;
        private readonly WeakReference<IReadOnlyList<TransferFile>> _files = new(item.Files);
        private readonly WeakReference<IReadOnlyList<string>> _received = new(item.ReceivedPaths);
        private readonly WeakReference<IReadOnlyList<ReceivedFile>> _receipts = new(item.ReceivedFiles);

        internal TransferItemViewModel? CurrentItem =>
            _item.TryGetTarget(out var current) && owner.IsCurrentTransfer(current) &&
            current.Id == _id && current.Direction == _direction && current.Phase == _phase &&
            Matches(_deviceId, current.DeviceId) && Matches(_destination, current.Destination) &&
            Matches(_files, current.Files) && Matches(_received, current.ReceivedPaths) &&
            Matches(_receipts, current.ReceivedFiles) ? current : null;

        private static bool Matches<T>(WeakReference<T>? original, T? value) where T : class =>
            original == null ? value == null : original.TryGetTarget(out var target) && ReferenceEquals(target, value);

        internal bool IsCurrent => CurrentItem != null;
        internal bool CanOpenFolder { get; } = item.Direction == TransferDirection.Receive && item.Phase == TransferPhase.Completed &&
            !string.IsNullOrWhiteSpace(item.Destination) && Path.IsPathFullyQualified(item.Destination);
        internal bool CanCopyAll => CanOpenFolder && CurrentItem is { } current &&
            current.ReceivedPaths.Count > 0 && current.ReceivedPaths.Count == current.Files.Count &&
            current.ReceivedFiles.Count == current.ReceivedPaths.Count;

        internal Task<string?> CopyAllAsync(uint sequence, Func<bool> isCurrent, Func<bool> focusForRetry,
            CancellationToken token) => CurrentItem is { } current
                ? CopyToClipboardAsync(current, null, sequence, isCurrent, token, focusForRetry)
                : Task.FromResult<string?>("传输记录已变化，请重新选择。");
    }

    private async Task CopyFilesAsync(TransferItemViewModel item, SavedFile[] selection, Button button, TextBlock feedback,
        bool asImage = false)
    {
        if (!item.Received || selection.Length == 0) return;
        var sequence = GetClipboardSequenceNumber();
        var record = new Record(model, item);
        if (!IsCurrent()) return;

        // 同一页上后发的复制优先。只有 UI 线程会取消 request，后台超时只取消文件准备。
        _fileCopy?.Cancel();
        using var request = new CancellationTokenSource();
        _fileCopy = request;
        using var hide = request.Token.Register(() => feedback.Visibility = Visibility.Collapsed);
        var original = button.Content;
        button.IsEnabled = false;
        button.Content = original is FontIcon ? new ProgressRing { IsActive = true, Width = 16, Height = 16 } : "复制中…";
        feedback.Visibility = Visibility.Visible;
        feedback.Text = asImage ? "正在准备复制图片…" : $"正在准备复制 {selection.Length} 个文件…";
        button.Unloaded += Cancel;
        model.PropertyChanged += AccountChanged;
        model.Transfers.CollectionChanged += RecordsChanged;
        try
        {
            var error = await CopyToClipboardAsync(item, selection, sequence, IsCurrent, request.Token, asImage: asImage);
            if (CancelIfStale()) return;
            if (error != null)
            {
                feedback.Text = error;
                return;
            }
            button.Content = original is FontIcon ? Glyph("\uE73E", 16) : "已复制";
            feedback.Text = asImage ? "已复制图片，可在聊天窗口中粘贴。" :
                $"已复制 {selection.Length} 个文件，可在文件资源管理器中粘贴。";
            await Task.Delay(1500, request.Token);
            if (!request.IsCancellationRequested) feedback.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            model.Transfers.CollectionChanged -= RecordsChanged;
            model.PropertyChanged -= AccountChanged;
            button.Unloaded -= Cancel;
            button.Content = original;
            button.IsEnabled = true;
            if (_fileCopy == request) _fileCopy = null;
        }

        bool IsCurrent() => record.IsCurrent && item.DetailsExpanded && IsCopyVisible(button);

        bool CancelIfStale()
        {
            if (!request.IsCancellationRequested && !IsCurrent()) request.Cancel();
            return request.IsCancellationRequested;
        }

        void Cancel(object sender, RoutedEventArgs args) => request.Cancel();
        void AccountChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!model.IsSignedIn || model.IsChangingAccount) request.Cancel();
        }
        void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (!model.IsCurrentTransfer(item)) request.Cancel();
        }
    }

    private static async Task<string?> CopyToClipboardAsync(TransferItemViewModel item, SavedFile[]? selection,
        uint sequence, Func<bool> isCurrent, CancellationToken cancellation, Func<bool>? focusForRetry = null,
        bool asImage = false)
    {
        const string clipboardChanged = "剪贴板已有新内容，本次复制已取消。";
        const string recordChanged = "传输记录已更改，请重新选择文件。";
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        preparation.CancelAfter(TimeSpan.FromSeconds(30));
        var token = preparation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent() || !item.Received || item.Destination is not { } destination) return recordChanged;
            if (sequence == 0) return "无法访问剪贴板，请重试。";
            if (sequence != GetClipboardSequenceNumber()) return clipboardChanged;

            selection ??= DescribeSavedFiles(item, out _);
            if (selection.Length == 0) throw new InvalidDataException();
            var paths = item.ReceivedPaths.ToHashSet(StringComparer.Ordinal);
            foreach (var file in selection)
                if (!paths.Remove(file.Path)) throw new InvalidDataException();

            await using var sources = new FileSendSources();
            var files = await Task.Run(() => PrepareFilesAsync(destination, selection, sources, token), token);
            token.ThrowIfCancellationRequested();
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetStorageItems(files, readOnly: true);
            if (asImage)
            {
                if (!isCurrent()) return recordChanged;
                if (sequence != GetClipboardSequenceNumber()) return clipboardChanged;
                if (await AddCopyImageAsync(data, selection, token) is { } error) return error;
            }
            // WindowsTextClipboard 也检查该标记，避免将手动复制的图片自动发回手机。
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new byte[sizeof(uint)].AsBuffer());
            var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };

            // 后台写入可能因缺少前台焦点被拒。仅通知入口可唤回窗口一次，沿用同一批句柄和原序号。
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!isCurrent()) return recordChanged;
                token.ThrowIfCancellationRequested();
                if (sequence != GetClipboardSequenceNumber()) return clipboardChanged;
                try
                {
                    if (Clipboard.SetContentWithOptions(data, options)) return null;
                }
                catch (UnauthorizedAccessException) { }
                catch (Exception) { break; }
                token.ThrowIfCancellationRequested();
                if (attempt != 0 || focusForRetry?.Invoke() != true) break;
            }
            return "无法写入剪贴板，请在传输记录中重试。";
        }
        catch (Exception error)
        {
            cancellation.ThrowIfCancellationRequested();
            return error switch
            {
                OperationCanceledException when preparation.IsCancellationRequested =>
                    asImage ? "准备图片超时，请重试。" : "准备文件超时，请分批复制。",
                InvalidDataException => "文件已更改或无法核对，请打开接收文件夹重新选择。",
                UnauthorizedAccessException => "无法访问已接收的文件，请检查文件权限。",
                IOException or FileSelectionException => "文件已移动、被占用或无法读取，请检查后重试。",
                _ => asImage ? "复制图片失败，请重试。" : "复制文件失败，请重试。"
            };
        }
    }

    private static bool IsCopyVisible(Button button)
    {
        // 切换页面只折叠父视图，按钮可能仍处于 Loaded 状态。
        if (!button.IsLoaded || button.XamlRoot?.IsHostVisible != true) return false;
        for (UIElement? element = button; element != null; element = VisualTreeHelper.GetParent(element) as UIElement)
            if (element.Visibility == Visibility.Collapsed) return false;
        return true;
    }

    private static string ReceivedDirectory(string destination)
    {
        if (!Path.IsPathFullyQualified(destination)) throw new InvalidDataException();
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (directory.StartsWith(@"\\?\", StringComparison.Ordinal) || directory.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException();
        return directory;
    }

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static FileSourceStamp HoldReceivedFile(string directory, SavedFile saved, FileSendSources sources,
        CancellationToken token)
    {
        var (path, original, expected) = saved;
        if (expected == null || original == null) throw new InvalidDataException();
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || path[^1] is ' ' or '.' ||
            !string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).IndexOfAny(InvalidFileNameChars) >= 0)
            throw new InvalidDataException();

        sources.HoldParents(path, token);
        var stamp = sources.HoldFile(path);
        if (stamp != expected || stamp.Length != original.Size) throw new InvalidDataException();
        return stamp;
    }

    private static async Task<IStorageItem[]> PrepareFilesAsync(string destination, SavedFile[] selection,
        FileSendSources sources, CancellationToken token)
    {
        var directory = ReceivedDirectory(destination);
        var files = new IStorageItem[selection.Length];
        for (int i = 0; i < selection.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var path = selection[i].Path;
            HoldReceivedFile(directory, selection[i], sources, token);
            token.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
            if (!string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            files[i] = file;
        }
        return files;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern uint GetClipboardSequenceNumber();
}
