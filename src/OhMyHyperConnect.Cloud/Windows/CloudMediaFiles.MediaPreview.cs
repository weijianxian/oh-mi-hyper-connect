using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public static partial class CloudMediaFiles
{
    // 按界面的冻结顺序预留相对路径。只读取选定位置的同名候选，不创建目录、下载原件或写入索引。
    public static async Task<ICloudMediaBackup> PlanBackupAsync(string folder, CloudLibrary library,
        CloudMediaBackupSettings settings, IReadOnlyList<CloudServiceItem> items, IProgress<int> progress,
        CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, library.Lifetime);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        if (settings.Options.Incremental && !library.SupportsMediaAccessCheck) throw new CloudItemAccessException();
        var selected = items.ToArray();
        var entries = new CloudMediaPreviewItem[selected.Length];
        var targets = new Dictionary<CloudServiceItem, BackupTarget>(ReferenceEqualityComparer.Instance);
        var reserved = new Dictionary<string, CloudServiceItem>(StringComparer.OrdinalIgnoreCase);
        long? rootId = null;
        for (var index = 0; index < selected.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            progress.Report(index);
            var item = selected[index];
            var label = library.MediaBackupGroup(item, settings);
            try
            {
                var name = BackupFileName(item);
                var group = GroupName(label);
                using var directory = new BackupDirectory(folder, group, create: false, token);
                rootId ??= directory.RootId;
                if (directory.RootId != rootId) throw new CloudMediaDestinationException();
                entries[index] = await PreviewFileAsync(directory, group, name, item, settings.Options.Incremental,
                    reserved, token).ConfigureAwait(false);
                targets.Add(item, new BackupTarget(group, directory.RootId, directory.GroupId));
            }
            catch (Exception error) when (error is CloudFolderException or InvalidDataException or PathTooLongException)
            {
                var reason = error is PathTooLongException ? "保存路径过长，请选择其他位置。" : error.Message;
                entries[index] = new CloudMediaPreviewItem(CloudMediaPreviewAction.Unavailable, item.Name,
                    item.Size is >= 0 ? item.Size : null, reason);
            }
        }
        token.ThrowIfCancellationRequested();
        return new BackupPlan(folder, library, settings.Options, targets, Array.AsReadOnly(entries));
    }

    private static async Task<CloudMediaPreviewItem> PreviewFileAsync(BackupDirectory directory, string? group,
        string name, CloudServiceItem item, bool incremental, Dictionary<string, CloudServiceItem> reserved,
        CancellationToken token)
    {
        var exists = group == null || directory.GroupId != null;
        if (incremental)
        {
            if (exists && await FindMatchAsync(directory.Folder, name, item, null, token).ConfigureAwait(false)
                is { } match)
                return new CloudMediaPreviewItem(CloudMediaPreviewAction.Skip,
                    Path.Join(group, Path.GetFileName(match)), item.Size);

            // 先前项目落盘后也会成为后续项目的候选。实际跳过仍须由保存器逐件复核。
            foreach (var (path, other) in reserved)
            {
                token.ThrowIfCancellationRequested();
                if (other.Size != item.Size || !string.Equals(other.Sha1, item.Sha1, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetDirectoryName(path), group ?? "", StringComparison.OrdinalIgnoreCase))
                    continue;
                var candidate = Path.GetFileName(path);
                if (candidate.Equals(name, StringComparison.OrdinalIgnoreCase) || IsNumberedCopy(name, candidate))
                    return new CloudMediaPreviewItem(CloudMediaPreviewAction.Skip, path, item.Size);
            }
        }

        for (var copy = 0; copy < MaxBackupNames; copy++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = copy == 0 ? name : CloudEntry.CopyName(name, copy);
            var relative = Path.Join(group, candidate);
            if (reserved.ContainsKey(relative) ||
                exists && BackupEntryExists(Path.Join(directory.Folder, candidate), out _))
                continue;
            reserved.Add(relative, item);
            var action = copy == 0 ? CloudMediaPreviewAction.Add : CloudMediaPreviewAction.Rename;
            return new CloudMediaPreviewItem(action, relative, item.Size);
        }
        throw TooManyCopies();
    }

    private sealed class BackupPlan(string folder, CloudLibrary library, CloudMediaBackupOptions options,
        Dictionary<CloudServiceItem, BackupTarget> targets, IReadOnlyList<CloudMediaPreviewItem> entries)
        : ICloudMediaBackup
    {
        public string Folder => folder;
        public IReadOnlyList<CloudMediaPreviewItem> Entries => entries;

        public Task<CloudMediaSaveResult> SaveAsync(CloudServiceItem item,
            Func<Stream, CancellationToken, Task> download, CancellationToken cancellationToken)
        {
            if (!targets.TryGetValue(item, out var target)) throw new CloudItemAccessException();
            return SaveBackupCoreAsync(folder, item, library, options, download, target, cancellationToken);
        }
    }
}
