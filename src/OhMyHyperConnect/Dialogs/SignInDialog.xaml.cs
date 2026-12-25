using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Dialogs;

public sealed partial class SignInDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly TaskScheduler _ui = TaskScheduler.FromCurrentSynchronizationContext();
    private readonly CancellationTokenSource _closed;
    private Task _attempt = Task.CompletedTask;

    public SignInDialog(MainViewModel viewModel, CancellationToken lifetime)
    {
        _viewModel = viewModel;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        InitializeComponent();
    }

    private void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _attempt = SignInAsync();
    }

    private void Retry_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_attempt.IsCompleted)
        {
            _attempt = SignInAsync();
        }
    }

    private async Task SignInAsync()
    {
        PrimaryButtonText = string.Empty;
        Failure.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;
        Status.Text = "正在获取二维码…";
        // 有效期由账号服务按本次二维码的服务端响应控制。
        var token = _closed.Token;
        try
        {
            await _viewModel.SignInAsync(bytes => Task.Factory.StartNew(
                () => DisplayCodeAsync(bytes, token), token, TaskCreationOptions.DenyChildAttach, _ui).Unwrap(), token);
            if (!_closed.IsCancellationRequested)
            {
                Hide();
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CodeImage.Source = null;
            CodeFrame.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
            Failure.Visibility = Visibility.Visible;
            Status.Text = ex switch
            {
                TimeoutException or OperationCanceledException => "二维码已过期或登录超时，请重新获取。",
                HttpRequestException => "无法连接小米账号服务，请检查网络后重试。",
                UnauthorizedAccessException => "无法保存登录信息，请检查本机文件权限。",
                _ => "登录未完成，请重试。"
            };
            PrimaryButtonText = ex is TimeoutException or OperationCanceledException ? "重新获取" : "重试";
        }
    }

    private async Task DisplayCodeAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false).AsRandomAccessStream();
        var image = new BitmapImage();
        await image.SetSourceAsync(stream).AsTask(token);
        token.ThrowIfCancellationRequested();
        CodeImage.Source = image;
        CodeFrame.Visibility = Visibility.Visible;
        LoadingRing.IsActive = false;
        Status.Text = "请使用小米手机扫码，并在手机上确认登录。";
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        _closed.Cancel();
        CodeImage.Source = null;
    }

    public async Task FinishAsync()
    {
        await _closed.CancelAsync();
        await _attempt;
        _closed.Dispose();
    }
}
