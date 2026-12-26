using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Dialogs;
using OhMyHyperConnect.ViewModels;
using Windows.Storage.Streams;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class CloudNoteImagePreview
{
    internal static async Task ShowAsync(CloudLibrary library, CloudServiceItem item, CloudNoteImage image,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken token)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var progress = new ProgressRing { IsActive = true, Width = 20, Height = 20 };
        var status = Detail("正在读取并校验图片…").Live().Centered();
        var message = Columns(8, [Auto, Star], progress, status);
        var photo = new CloudPhotoView("笔记图片", Detail(), message,
            new HyperlinkButton { Visibility = Visibility.Collapsed }, closed.Token);
        photo.Original.Visibility = Visibility.Collapsed;
        var dialog = new ContentDialog
        {
            Title = "笔记图片",
            CloseButtonText = "关闭",
            Content = photo.View
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1640d;
        dialog.Resources["ContentDialogMaxHeight"] = 1400d;
        dialog.PreviewKeyDown += photo.HandleKey;
        byte[]? bytes = null;
        IRandomAccessStream? stream = null;
        Task loading = Task.CompletedTask;
        Exception? denied = null;
        dialog.Opened += (_, _) => loading = LoadAsync(closed.Token);
        dialog.Closing += (_, _) => closed.Cancel();
        try
        {
            await showDialog(dialog, token);
        }
        finally
        {
            try
            {
                await closed.CancelAsync();
                await loading;
                await photo.StopAsync();
            }
            finally
            {
                stream?.Dispose();
                if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
        if (denied != null) throw denied;

        async Task LoadAsync(CancellationToken cancellationToken)
        {
            try
            {
                bytes = await Task.Run(() => library.ReadNoteImageAsync(item, image, cancellationToken),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
                await photo.ShowAsync(stream, original: true, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                message.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is CloudItemAccessException or CloudEncryptionException or
                CloudVerificationRequiredException or CloudLoginRequiredException)
            {
                // 关闭只取消未完成的读取，已确认的权限变化仍须交给原阅读器。
                denied = error;
                if (!cancellationToken.IsCancellationRequested) dialog.Hide();
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                photo.Clear();
                status.Text = error switch
                {
                    CloudNoteImageException => error.Message,
                    _ when bytes != null => "Windows 无法显示这张图片。",
                    _ => CloudLibraryViewModel.FailureMessage(error, CloudService.Notes)
                };
            }
            finally
            {
                progress.IsActive = false;
                progress.Visibility = Visibility.Collapsed;
            }
        }
    }
}
