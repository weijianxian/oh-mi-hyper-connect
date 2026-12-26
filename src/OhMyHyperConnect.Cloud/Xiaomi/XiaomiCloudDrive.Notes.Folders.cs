// 独立实现。网页版 folders 字段参考 micloud-cli 8f7f043，混合条目和置顶时间参考 xiaomi-interconnect da220f1。
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudNoteVisibility
{
    private const int NoteFolderLimit = 16_384;

    // 只保留本次登录已读取的分页链。续期或切换账号后，旧会话的索引随会话一起回收。
    private readonly ConditionalWeakTable<XiaomiDriveSession, NoteFolderIndex> _noteFolders = new();
    private readonly ConditionalWeakTable<CloudServiceItem, NoteOrigin> _noteOwners = new();

    bool ICloudNoteVisibility.IsNoteVisible(CloudServiceItem item) => IsNoteVisible(item);

    private bool IsNoteVisible(CloudServiceItem item)
    {
        var session = _session;
        return session != null && _noteOwners.TryGetValue(item, out var owner) &&
            owner.Session.TryGetTarget(out var original) && ReferenceEquals(session, original) &&
            _noteFolders.TryGetValue(session, out var index) && !index.Unavailable.Contains(item.Id) &&
            item.Note is { } metadata && index.Resolve(metadata.FolderId, out var name) == NoteFolderAccess.Visible &&
            name == metadata.FolderName;
    }

    private enum NoteFolderAccess { Visible, Restricted, Incomplete }
    private sealed record NoteFolder(string Name, string? ParentId);
    private sealed record NoteFolderPage(string? Cursor, string? Next, Dictionary<string, NoteFolder?> Folders,
        HashSet<string> Unavailable);
    private sealed record NoteFolderIndex(List<NoteFolderPage> Pages, Dictionary<string, NoteFolder?> Folders)
    {
        public HashSet<string> Unavailable { get; } = new(StringComparer.Ordinal);

        public void FinishPage()
        {
            // 仅在发布新索引前合并。重读某一页时，它的旧撤权信息也随该页一起替换。
            if (Pages.Sum(page => page.Unavailable.Count) > 50_000) throw IncompleteList();
            foreach (var page in Pages) Unavailable.UnionWith(page.Unavailable);
        }

        public NoteFolderAccess Resolve(string? id, out string? name)
        {
            name = null;
            // 缺失、冲突或循环的父链不能证明文件夹可见，也不能把其中的笔记归入未分类。
            for (var depth = 0; id != null; depth++)
            {
                if (depth >= 128 || !Folders.TryGetValue(id, out var folder)) return NoteFolderAccess.Incomplete;
                if (folder == null) return NoteFolderAccess.Restricted;
                name ??= folder.Name;
                id = folder.ParentId;
            }
            return NoteFolderAccess.Visible;
        }
    }

    private static IEnumerable<JsonElement> NoteRows(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var rows)) yield break;
        if (rows.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            yield return row;
        }
    }

    private static string? NoteFolderId(JsonElement entry, string field = "folderId")
    {
        var id = Field(entry, field)?.Trim();
        if (string.IsNullOrEmpty(id)) return null;
        CheckedId(id);
        if (!id.All(char.IsAsciiDigit))
            return entry.GetProperty(field).ValueKind == JsonValueKind.String ? id : throw InvalidResponse();
        id = id.TrimStart('0');
        return id.Length == 0 ? null : id;
    }

    private NoteFolderIndex ReadNoteFolders(JsonElement data, string? page, string? next,
        NoteFolderIndex? previous, HashSet<string> unavailable, CancellationToken token)
    {
        var local = new Dictionary<string, NoteFolder?>(StringComparer.Ordinal);
        foreach (var row in NoteRows(data, "folders")) AddFolder(row);
        foreach (var row in NoteRows(data, "entries"))
        {
            token.ThrowIfCancellationRequested();
            if (IsNoteFolder(row)) AddFolder(row);
        }

        // 重读原页时替换整页记录。只有游标仍连续时，前后页的文件夹才可互相引用。
        var pages = previous?.Pages.ToList() ?? [];
        var current = new NoteFolderPage(page, next, local, unavailable);
        var index = pages.FindIndex(p => p.Cursor == page);
        if (index < 0)
        {
            if (page == null || pages.Count == 0 || pages[^1].Next != page) pages.Clear();
            pages.Add(current);
        }
        else
        {
            if (pages[index].Next != next) pages.RemoveRange(index + 1, pages.Count - index - 1);
            pages[index] = current;
        }
        if (pages.Count > 1000 || pages.Sum(p => p.Folders.Count) > NoteFolderLimit ||
            pages[^1].Next is { } tail && pages.Any(p => p.Cursor == tail)) throw IncompleteList();

        var folders = new Dictionary<string, NoteFolder?>(StringComparer.Ordinal);
        foreach (var part in pages)
        {
            token.ThrowIfCancellationRequested();
            foreach (var (id, folder) in part.Folders) Merge(folders, id, folder);
        }
        return new NoteFolderIndex(pages, folders);

        void AddFolder(JsonElement row)
        {
            token.ThrowIfCancellationRequested();
            string? id;
            try { id = NoteFolderId(row, "id"); }
            catch (InvalidDataException) { return; }
            if (id is null or "2") return;
            if (local.Count >= NoteFolderLimit) throw IncompleteList();
            try
            {
                Merge(local, id, ReadNoteFolder(row));
            }
            catch (Exception error) when (error is InvalidDataException or CloudEncryptionException { IsRoot: false })
            {
                // 隔离单个文件夹的异常标记、设置或附加信息，同时撤下同 ID 的旧名称。
                Merge(local, id, null);
            }
        }

        // 同一 ID 的任一副本受限、已删除或归属冲突，都不能从另一副本恢复名称。
        static void Merge(Dictionary<string, NoteFolder?> target, string id, NoteFolder? folder)
        {
            if (!target.TryAdd(id, folder) && target[id] != folder) target[id] = null;
        }
    }

    private NoteFolder? ReadNoteFolder(JsonElement row)
    {
        // 笔记正文的记录信封没有定义文件夹名称的解密方式，不能据此放行 subject。
        if (Field(row, "status")?.ToLowerInvariant() is not (null or "normal" or "0") ||
            Field(row, "type") != null && !IsNoteFolder(row) ||
            !CheckNoteAccess(row, out _, out var parent, skipRestricted: true, allowRecordEnvelope: false))
            return null;
        var name = Field(row, "subject")?.Trim();
        return new NoteFolder(string.IsNullOrEmpty(name) ? "未命名文件夹" : NotePreview(name, 120), parent);
    }

    private void CheckNoteFolder(string? id, CloudServiceItem item)
    {
        if (item.Note is { } note && (note.FolderId != id || !IsNoteVisible(item)))
            throw new CloudEncryptionException(isUnconfirmed: true);
        if (id == null) return;
        var session = _session ?? throw new CloudLoginRequiredException();
        if (!_noteFolders.TryGetValue(session, out var index))
            throw new CloudEncryptionException(isUnconfirmed: true);
        switch (index.Resolve(id, out _))
        {
            case NoteFolderAccess.Restricted: throw new CloudItemAccessException();
            case NoteFolderAccess.Incomplete: throw new CloudEncryptionException(isUnconfirmed: true);
        }
    }
}
