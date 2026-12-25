using System.Security.Cryptography;
using System.Text;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

internal sealed class CloudFilesSnapshot
{
    internal const int RootIdentityLength = SHA256.HashSizeInBytes;
    internal const int FileIdentityLength = 4 * SHA256.HashSizeInBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _rootIdentity;
    private readonly bool _isPartial;

    internal sealed record Entry(string Path, CloudItem Item, byte[] Identity)
    {
        public List<Entry> Children { get; } = [];
        public long? ExistingId { get; set; }
        public bool Update { get; set; }
        public bool Reattach { get; set; }
    }

    internal List<Entry> Children { get; } = [];
    internal Dictionary<string, Entry> ByPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<(string Path, long FileId)> Removed { get; } = [];

    internal static string NormalizeRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        root = Path.TrimEndingDirectorySeparator(root.Replace('/', '\\'));
        if (root.Length <= 3 || !char.IsAsciiLetter(root[0]) || root[1..3] != @":\")
            throw new ArgumentException("云盘目录须为本地盘符下的独立文件夹。", nameof(root));

        foreach (var segment in root[3..].Split('\\'))
            CheckName(segment);
        return Path.GetFullPath(root);
    }

    internal static byte[] RootIdentity(string root, string accountId, string userSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (accountId.Contains('\0'))
            throw new ArgumentException("云盘账号标识无效。", nameof(accountId));
        return Digest($"OhMyHyperConnect.Cloud/v1\0{userSid}\0{accountId}\0{root.ToUpperInvariant()}");
    }

    internal CloudFilesSnapshot(byte[] rootIdentity, CloudSnapshot snapshot, CancellationToken token)
    {
        _rootIdentity = rootIdentity;
        _isPartial = snapshot.ProtectedCount > 0;
        foreach (var (relativePath, item) in snapshot.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = relativePath.Replace('/', '\\');
            var name = Path.GetFileName(path);
            CheckName(name);
            if (Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(item.Id) || item.Id.Contains('\0') ||
                item.Size < 0 || item.Revision?.Contains('\0') == true)
                throw new InvalidDataException($"云盘条目无效「{path}」。");

            var siblings = Children;
            if (path != name)
            {
                var parentPath = path[..^(name.Length + 1)];
                if (!ByPath.TryGetValue(parentPath, out var parent) || !parent.Item.IsFolder ||
                    path != Path.Combine(parent.Path, name))
                    throw new InvalidDataException($"云盘条目的父目录无效「{path}」。");
                siblings = parent.Children;
            }

            var entry = new Entry(path, item, MakeIdentity(rootIdentity, path, item));
            if (!ByPath.TryAdd(path, entry))
                throw new InvalidDataException($"云盘存在同名条目「{path}」。");
            siblings.Add(entry);
        }
    }

    private static void CheckName(string name)
    {
        if (!CloudEntry.IsValidName(name))
            throw new InvalidDataException("云盘路径包含无效的 Windows 文件名。");
    }

    private static byte[] Digest(string value) => SHA256.HashData(Utf8.GetBytes(value));

    private static byte[] MakeIdentity(byte[] rootIdentity, string path, CloudItem item)
    {
        var key = Digest(item.Id);
        var hash = item.Sha1?.ToUpperInvariant();
        if (!item.IsFolder && !string.IsNullOrEmpty(hash) && (hash.Length != 40 || !hash.All(Uri.IsHexDigit)))
            throw new InvalidDataException($"云盘文件「{path}」的 SHA1 无效。");
        var version = item.IsFolder ? "" : FormattableString.Invariant(
            $"{item.Size}\0{hash}\0{item.Revision}\0{item.Modified?.UtcTicks}");
        return [.. rootIdentity, .. PathKey(path, item.IsFolder), .. key, .. Digest(version)];
    }

    private static byte[] PathKey(string path, bool isFolder) => Digest($"{path}\0{isFolder}");

    internal static bool MatchesPath(ReadOnlySpan<byte> identity, string path, bool isFolder) =>
        identity.Length == FileIdentityLength &&
        identity.Slice(RootIdentityLength, RootIdentityLength).SequenceEqual(PathKey(path, isFolder));

    // 缺席可能来自受保护的父目录。仅保留原位置的可信内容，不将其加入本次可读条目。
    internal bool PreserveMissing(string path, bool directory, ReadOnlySpan<byte> identity)
    {
        if (!_isPartial) return false;
        if (!identity.StartsWith(_rootIdentity) || !MatchesPath(identity, path, directory))
            throw Conflict(path);
        return true;
    }

    internal static bool CanRemove(string path, bool directory, ReadOnlySpan<byte> identity,
        in CloudFilesNative.PlaceholderInfo info, bool fullyPresent) =>
        info.InSync == 1 && info.ModifiedSize == 0 && info.OnDiskSize == 0 && info.PropertiesSize == 0 &&
        info.PinState is 0 or 2 && (directory || !fullyPresent) && MatchesPath(identity, path, directory);

    // 变更只允许作用于原条目的纯线上版本。已有本地内容、异名移动和同名替换均交给用户处理。
    internal static bool NeedsUpdate(Entry entry, ReadOnlySpan<byte> previous, long size, long onDisk, uint pin)
    {
        if (previous.SequenceEqual(entry.Identity) && (entry.Item.IsFolder || size == entry.Item.Size))
            return false;
        if (!entry.Item.IsFolder && onDisk == 0 && pin != 1 && previous.Length == FileIdentityLength &&
            previous[..^RootIdentityLength].SequenceEqual(entry.Identity.AsSpan()[..^RootIdentityLength]) &&
            !previous.SequenceEqual(entry.Identity))
            return true;
        throw Conflict(entry.Path);
    }

    internal static string DisplayPath(string path)
    {
        if (Path.IsPathRooted(path)) return "所选云盘目录";
        var visible = new string(path.Select(c => char.IsControl(c) ||
            c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' or '「' or '」' ? '�' : c).ToArray());
        return visible.Length <= 180 ? visible : string.Concat("…", visible.AsSpan(visible.Length - 179));
    }

    internal static CloudFolderException Conflict(string path) =>
        new($"云盘目录存在外部内容、本地修改或版本冲突「{DisplayPath(path)}」。请先移出冲突项再刷新，或选择其他空目录。");
}
