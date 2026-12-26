using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class UpdateSetting
{
    private readonly CancellationToken _lifetime;
    private readonly Button _check = new() { Content = "检查更新" };
    private readonly TextBlock _status = Detail("从 GitHub 查询最新稳定版。").Live();
    private readonly HyperlinkButton _release = new() { Content = "查看发布页", Visibility = Visibility.Collapsed };
    private CancellationTokenSource? _active;

    internal Border View { get; }
    internal Task PendingCheck { get; private set; } = Task.CompletedTask;

    internal UpdateSetting(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uE72C", 22),
            Stack(3, new TextBlock { Text = "应用更新", TextWrapping = TextWrapping.Wrap },
                _status, _release).Centered(),
            _check.OnClick(CheckOrCancel).Centered()));
        View.Unloaded += (_, _) => _active?.Cancel();
    }

    private void CheckOrCancel(object sender, RoutedEventArgs args)
    {
        if (_lifetime.IsCancellationRequested) return;
        if (_active != null)
        {
            _active.Cancel();
            return;
        }
        if (PendingCheck.IsCompleted) PendingCheck = CheckAsync();
    }

    private async Task CheckAsync()
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _active = request;
        _release.Visibility = Visibility.Collapsed;
        _release.ClearValue(HyperlinkButton.NavigateUriProperty);
        _check.Content = "取消检查";
        _status.Text = "正在检查更新…";

        ReleaseCheckResult result;
        try
        {
            result = await ReleaseChecker.CheckAsync(request.Token);
        }
        catch (OperationCanceledException) { result = new("检查更新超时，请重试。"); }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            result = new("GitHub 返回的发布信息过大，无法检查更新。");
        }
        catch (HttpRequestException) { result = new("无法连接 GitHub，请检查网络后重试。"); }
        catch (Exception) { result = new("无法读取 GitHub 发布信息，请稍后重试。"); }
        finally { _active = null; }

        if (_lifetime.IsCancellationRequested) return;
        _check.Content = "检查更新";
        if (request.IsCancellationRequested) result = new("已取消检查。");
        _status.Text = result.Message;
        if (result.ReleasePage is { } page)
        {
            _release.NavigateUri = page;
            _release.Visibility = Visibility.Visible;
        }
    }
}
