using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private async Task SelectFileAsync(TransferItemViewModel item, string path, Button button)
    {
        if (!model.IsCurrentTransfer(item) || !item.Received || item.Destination is not { } destination ||
            !item.ReceivedPaths.Contains(path, StringComparer.Ordinal)) return;

        using var request = new CancellationTokenSource();
        button.IsEnabled = false;
        button.Unloaded += Cancel;
        model.PropertyChanged += AccountChanged;
        model.Transfers.CollectionChanged += RecordsChanged;
        try
        {
            await Task.Run(() => SelectInExplorer(destination, path, request.Token), request.Token);
        }
        catch (Exception error)
        {
            if (request.IsCancellationRequested || !model.IsCurrentTransfer(item)) return;
            model.Error = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => "找不到已接收的文件，可能已移动或删除。",
                UnauthorizedAccessException => "无法访问已接收的文件，请检查文件权限。",
                _ => "无法选中文件，请打开接收文件夹查看。"
            };
        }
        finally
        {
            model.Transfers.CollectionChanged -= RecordsChanged;
            model.PropertyChanged -= AccountChanged;
            button.Unloaded -= Cancel;
            button.IsEnabled = true;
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

    private static void SelectInExplorer(string destination, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(destination) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)),
                StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException();

        // 传给 Shell 的是已提交文件的绝对标识。选择数为零时，系统打开父目录并选中这一项。
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
        nint id = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            Marshal.ThrowExceptionForHR(SHParseDisplayName(path, 0, out id, 0, 0));
            token.ThrowIfCancellationRequested();
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(id, 0, 0, 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(id);
            CoUninitialize();
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint context, out nint id, uint attributes, nint result);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint id, uint count, nint children, uint flags);
}
