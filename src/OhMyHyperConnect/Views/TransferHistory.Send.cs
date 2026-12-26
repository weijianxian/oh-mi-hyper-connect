using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    internal Task RetryBatchAsync(FileSendHistory.Batch batch)
    {
        var item = model.Transfers.FirstOrDefault(batch.CanRetry);
        if (item != null) return sendFromHistory(new SendRequest(model, item, batch, retry: true));
        model.Error = "传输记录已变化，请重新选择。";
        return Task.CompletedTask;
    }

    private void AddSendAgainButton(Panel actions, TransferItemViewModel item, bool chooseDevices = false)
    {
        var button = new Button { Visibility = Visibility.Collapsed };
        actions.Children.Add(button);
        actions.Loaded += (_, _) =>
        {
            model.SendHistory.Changed += Update;
            item.PropertyChanged += Changed;
            Update();
        };
        actions.Unloaded += (_, _) =>
        {
            model.SendHistory.Changed -= Update;
            item.PropertyChanged -= Changed;
        };
        button.Click += async (_, _) =>
        {
            var batch = model.SendHistory.Find(item);
            if (batch == null) return;
            await sendFromHistory(new SendRequest(model, item, batch, retry: item.Failed && !chooseDevices));
        };

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName)) Update();
        }

        void Update()
        {
            var batch = model.SendHistory.Find(item);
            var retry = item.Failed && !chooseDevices;
            if (batch == null || (retry && !batch.CanRetry(item)))
            {
                button.Visibility = Visibility.Collapsed;
                return;
            }
            button.Visibility = Visibility.Visible;
            if (retry)
            {
                button.Content = batch.Multiple ? "重试失败设备" : "重试";
                button.Tip($"仅重试本批次中发送失败的 {batch.Failures.Count} 台设备");
            }
            else
            {
                button.Content = chooseDevices ? "选择设备重新发送" : "重新发送";
                button.Tip("预览文件并重新选择接收设备");
            }
        }
    }

    internal sealed class SendRequest(MainViewModel owner, TransferItemViewModel item,
        FileSendHistory.Batch? batch = null, bool retry = false, SavedFile[]? saved = null)
    {
        private readonly Record _record = new(owner, item);
        internal FileSendHistory.Batch? Retry => FailedTargets == null ? null : batch;
        internal IReadOnlyDictionary<string, Guid>? FailedTargets { get; } = retry && batch != null
            ? new Dictionary<string, Guid>(batch.Failures, StringComparer.Ordinal) : null;

        internal bool IsCurrent
        {
            get
            {
                if (!_record.IsCurrent || item.IsActive) return false;
                if (batch == null) return item.Received && saved is { Length: > 0 };
                if (owner.SendHistory.Find(item) != batch) return false;
                return FailedTargets == null || (batch.CanRetry(item) && FailedTargets.All(target =>
                    batch.Failures.TryGetValue(target.Key, out var id) && id == target.Value));
            }
        }

        internal async Task<IReadOnlyList<FileItem>> ReadFilesAsync(CancellationToken token)
        {
            if (!IsCurrent) throw new FileSelectionException("传输记录已变化，请重新选择。");
            if (batch != null)
            {
                await Task.Run(() =>
                {
                    using var sources = new FileSendSources();
                    sources.Verify(batch.Files, token);
                }, token);
                return batch.Files;
            }

            var destination = item.Destination!;
            var received = item.ReceivedPaths;
            var manifest = item.Files;
            return await Task.Run(() => ReadSavedFiles(destination, received, manifest, saved!, token), token);
        }
    }

    private static FileItem[] ReadSavedFiles(string destination, IReadOnlyList<string> received,
        IReadOnlyList<TransferFile> manifest, SavedFile[] selection, CancellationToken token)
    {
        if (selection.Length is 0 or > 1000 || selection.Length > received.Count || received.Count > manifest.Count)
            throw new InvalidDataException();
        var directory = ReceivedDirectory(destination);
        var paths = received.ToHashSet(StringComparer.Ordinal);
        var identities = new HashSet<(uint Volume, ulong Index)>();
        var files = new FileItem[selection.Length];
        using var sources = new FileSendSources();
        for (int i = 0; i < selection.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var saved = selection[i];
            if (!paths.Remove(saved.Path)) throw new InvalidDataException();
            var stamp = HoldReceivedFile(directory, saved, sources, token);
            if (!identities.Add((stamp.Volume, stamp.Index))) throw new InvalidDataException();
            var file = new TransferFile(Path.GetFileName(saved.Path), stamp.Length);
            files[i] = new FileItem(file, saved.Path) { Source = stamp };
        }
        return files;
    }
}
