namespace OhMyHyperConnect.Core.Cloud;

/// <summary>文件夹按标识筛选。未分类笔记没有文件夹标识，未置顶笔记没有置顶时间。</summary>
public sealed record CloudNoteMetadata(string? FolderId, string? FolderName, DateTimeOffset? PinnedAt,
    DateTimeOffset? Created);
