using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudVerificationDialog : ContentDialog, IAsyncDisposable
{
    private const string CodePrompt = "请输入小米信任设备上收到的 6 位数字验证码。";
    private readonly CloudLibrary _library;
    private readonly CloudService _service;
    private readonly CancellationTokenSource _closed;
    private readonly Button _send = new() { Content = "发送验证码" };
    private readonly PasswordBox _code = new PasswordBox
    {
        PlaceholderText = "6 位数字验证码",
        MaxLength = 6,
        MinWidth = 0,
        IsEnabled = false,
        PasswordRevealMode = PasswordRevealMode.Hidden,
        InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.NumericPin } } }
    }.Named("6 位数字验证码");
    private readonly TextBlock _status = Detail("此内容已启用高级数据保护。请在小米信任设备上获取验证码。").Live();
    private Task _attempt = Task.CompletedTask;
    private Task? _cancellation;

    internal bool Verified { get; private set; }

    internal CloudVerificationDialog(CloudLibrary library, CloudService service, CancellationToken token)
    {
        _library = library;
        _service = service;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        Style = Ui.Style("DefaultContentDialogStyle");
        var gallery = service is CloudService.Gallery or CloudService.Albums;
        Title = gallery ? "验证设备以查看云相册" : "验证设备";
        if (gallery)
            _status.Text = "云相册已启用高级数据保护。请向小米信任设备发送验证码。本次验证在当前登录期间最多有效 1 小时。";
        PrimaryButtonText = "验证并继续";
        IsPrimaryButtonEnabled = false;
        CloseButtonText = "取消";
        Content = Stack(12, _status, Columns(8, [Star, Auto], _code, _send), CloudPage.CreateWebLink(service));

        _send.Click += (_, _) =>
        {
            if (_send.IsEnabled && _attempt.IsCompleted && !_closed.IsCancellationRequested)
                _attempt = RunAsync(null);
        };
        _code.PasswordChanged += (_, _) =>
        {
            var value = _code.Password;
            var digits = value.All(char.IsAsciiDigit);
            IsPrimaryButtonEnabled = _code.IsEnabled && digits && value.Length == 6;
            if (value.Length > 0) _status.Text = digits ? CodePrompt : "验证码只能包含数字 0–9。";
        };
        PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (!IsPrimaryButtonEnabled || !_attempt.IsCompleted || _closed.IsCancellationRequested) return;
            var value = _code.Password;
            if (value.Length == 6 && value.All(char.IsAsciiDigit))
                _attempt = RunAsync(value.ToCharArray());
        };
        Closing += (_, _) => _ = CancelAsync();
    }

    private async Task RunAsync(char[]? code)
    {
        _send.IsEnabled = _code.IsEnabled = IsPrimaryButtonEnabled = false;
        _code.Password = string.Empty;
        var allowInput = code != null;
        var allowSend = true;
        _status.Text = code == null ? "正在发送验证码…" : "正在验证设备…";
        // 发送和验证的总时限由云服务适配器统一管理，验证可能还需要补取历史版本。
        var token = _closed.Token;
        try
        {
            if (code == null)
            {
                await _library.RequestVerificationCodeAsync(_service, token);
                token.ThrowIfCancellationRequested();
                _status.Text = CodePrompt;
                _send.Content = "重新发送";
                allowInput = true;
            }
            else
            {
                await _library.VerifyDeviceAsync(_service, code, token);
                token.ThrowIfCancellationRequested();
                Verified = true;
                Hide();
            }
        }
        catch (Exception) when (_closed.IsCancellationRequested)
        {
        }
        catch (CloudVerificationException error)
        {
            _status.Text = error.Message;
            if (error.RequiresNewCode) allowInput = false;
        }
        catch (Exception error)
        {
            if (error is CloudEncryptionException or CloudItemAccessException or CloudLoginRequiredException)
                allowSend = allowInput = false;
            _status.Text = error switch
            {
                TimeoutException or OperationCanceledException => "请求超时，请重试。",
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                    => "请求过于频繁，请稍后重试。",
                HttpRequestException => "无法连接小米云服务，请检查网络后重试。",
                CloudEncryptionException or CloudItemAccessException or CloudLoginRequiredException =>
                    CloudLibraryViewModel.FailureMessage(error),
                _ => "设备验证未完成，请稍后重试。"
            };
        }
        finally
        {
            if (code != null) Array.Clear(code);
            if (!Verified && !_closed.IsCancellationRequested)
            {
                _send.IsEnabled = allowSend;
                _code.IsEnabled = allowInput;
                DefaultButton = allowInput ? ContentDialogButton.Primary : ContentDialogButton.None;
                if (allowInput) _code.Focus(FocusState.Programmatic);
                else if (allowSend) _send.Focus(FocusState.Programmatic);
            }
        }
    }

    private Task CancelAsync()
    {
        _code.Password = string.Empty;
        return _cancellation ??= _closed.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        using (_closed) await Task.WhenAll(CancelAsync(), _attempt);
    }
}
