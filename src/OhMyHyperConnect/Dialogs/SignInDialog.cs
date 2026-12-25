using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

public sealed partial class SignInDialog : ContentDialog
{
    private readonly Func<Func<ReadOnlyMemory<byte>, Task>, CancellationToken, Task> _signIn;
    private readonly TaskScheduler _ui = TaskScheduler.FromCurrentSynchronizationContext();
    private readonly CancellationTokenSource _closed;
    private Task? _cancellation;
    private Task _attempt = Task.CompletedTask;
    private readonly ProgressRing _loadingRing = new() { IsActive = true };
    private readonly Image _codeImage = new Image { Width = 200, Height = 200, Stretch = Stretch.Uniform }
        .Named("小米账号登录二维码");
    private readonly Border _codeFrame;
    private readonly Grid _codeArea;
    private readonly HyperlinkButton _webLink = CloudPage.CreateWebLink();
    private readonly FontIcon _failure = Glyph("\uE783", 24)
        .Themed(static icon => icon.Foreground = Brush("SystemFillColorCautionBrush"));
    private readonly TextBlock _status = new TextBlock
    {
        Text = "正在获取二维码…",
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center
    }.Live();

    public SignInDialog(MainViewModel viewModel, CancellationToken lifetime)
        : this("登录小米账号", viewModel.SignInAsync, lifetime)
    {
    }

    internal SignInDialog(string title, Func<Func<ReadOnlyMemory<byte>, Task>, CancellationToken, Task> signIn,
        CancellationToken lifetime)
    {
        _signIn = signIn;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Style = Ui.Style("DefaultContentDialogStyle");
        Title = title;
        CloseButtonText = "取消";
        _codeFrame = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Colors.White),
            Padding = new Thickness(8),
            CornerRadius = (CornerRadius)Application.Current.Resources["ControlCornerRadius"],
            Child = _codeImage,
            Visibility = Visibility.Collapsed
        };
        _codeArea = new Grid { Height = 216, Children = { _loadingRing, _codeFrame } };
        _webLink.HorizontalAlignment = HorizontalAlignment.Center;
        _webLink.Visibility = _failure.Visibility = Visibility.Collapsed;
        Content = Stack(16, _codeArea, _failure, _status, _webLink);
        Opened += Dialog_Opened;
        Closing += Dialog_Closing;
        PrimaryButtonClick += Retry_Click;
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
        CloseButtonText = "取消";
        _webLink.Visibility = _failure.Visibility = Visibility.Collapsed;
        _codeArea.Visibility = Visibility.Visible;
        _loadingRing.IsActive = true;
        _status.Text = "正在获取二维码…";
        // 有效期由账号服务按本次二维码的服务端响应控制。
        var token = _closed.Token;
        try
        {
            await _signIn(bytes => Task.Factory.StartNew(
                () => DisplayCodeAsync(bytes, token), token, TaskCreationOptions.DenyChildAttach, _ui).Unwrap(), token);
            if (!_closed.IsCancellationRequested)
            {
                Hide();
            }
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            _codeImage.Source = null;
            _codeFrame.Visibility = Visibility.Collapsed;
            _loadingRing.IsActive = false;
            _codeArea.Visibility = Visibility.Collapsed;
            if (ex is CloudEncryptionException { IsUnconfirmed: false })
            {
                _status.Text = "云盘根目录受保护，请在小米云服务中查看。";
                _webLink.Visibility = Visibility.Visible;
                CloseButtonText = "关闭";
                return;
            }
            _failure.Visibility = Visibility.Visible;
            _status.Text = ex switch
            {
                CloudEncryptionException or CloudLoginRequiredException => ex.Message,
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
        _codeImage.Source = image;
        _codeFrame.Visibility = Visibility.Visible;
        _loadingRing.IsActive = false;
        _status.Text = "请使用小米手机扫码，并在手机上确认登录。";
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        _cancellation ??= _closed.CancelAsync();
        _codeImage.Source = null;
    }

    public async Task FinishAsync()
    {
        try
        {
            await Task.WhenAll(_cancellation ??= _closed.CancelAsync(), _attempt);
        }
        finally
        {
            _closed.Dispose();
        }
    }
}
