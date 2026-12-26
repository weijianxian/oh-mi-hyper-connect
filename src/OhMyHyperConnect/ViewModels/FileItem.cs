using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

public sealed class FileItem
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    public FileItem(TransferFile file, string? path = null, Action<FileItem>? remove = null)
    {
        Path = path ?? file.Name;
        FileName = file.Name;
        Size = file.Size;
        SizeText = FormatSize(file.Size);
        // 将扩展名单独排版，窄窗口只截断文件名主体。
        int dot = file.Name.LastIndexOf('.');
        bool hasExtension = dot > 0 && file.Name.Length - dot <= 12;
        Name = hasExtension ? file.Name[..dot] : file.Name;
        Extension = hasExtension ? file.Name[dot..] : string.Empty;
        if (remove is not null)
        {
            RemoveCommand = new RelayCommand(() => remove(this));
        }
    }

    internal FileSourceStamp? Source { get; init; }
    internal bool FromFolder { get; init; }
    internal string FileName { get; }
    public string Path { get; }
    public string Name { get; }
    public string Extension { get; }
    public long Size { get; }
    public string SizeText { get; }
    public IRelayCommand? RemoveCommand { get; }
    public bool CanRemove => RemoveCommand is not null;
    public string RemoveLabel => $"移除 {FileName}";

    public static string Summary(IReadOnlyCollection<FileItem> files) =>
        $"{files.Count} 个文件 · {FormatSize(files.Sum(file => (decimal)file.Size))}";

    public static string FormatSize(decimal bytes)
    {
        int unit = 0;
        while (bytes >= 1024 && unit < SizeUnits.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return $"{bytes:0.##} {SizeUnits[unit]}";
    }
}
