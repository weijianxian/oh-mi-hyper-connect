using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudFindDevicesDialog : ContentDialog, IAsyncDisposable
{
    private readonly CloudBridge _bridge;
    private readonly CancellationTokenSource _closed;
    private readonly ObservableCollection<CloudFindDevice> _devices = [];
    private readonly ListView _list;
    private readonly TextBlock _status = Detail().Live();
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed };
    private readonly HyperlinkButton _web = new()
    {
        Content = "打开查找设备网页版",
        NavigateUri = new Uri("https://i.mi.com/find"),
        Visibility = Visibility.Collapsed
    };
    private Task _reading = Task.CompletedTask;
    private Task? _cancellation;

    internal static async Task OpenAsync(CloudBridge bridge,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken token)
    {
        // 在进入窗口对话框队列前固定授权。排队期间换账号也会撤销这次点击。
        var library = bridge.Library;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, library?.Lifetime ?? default);
        await using var dialog = new CloudFindDevicesDialog(bridge, library != null, scope.Token);
        try { await showDialog(dialog, scope.Token); }
        catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
    }

    private CloudFindDevicesDialog(CloudBridge bridge, bool signedIn, CancellationToken token)
    {
        _bridge = bridge;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        Style = Ui.Style("DefaultContentDialogStyle");
        Title = "查找设备";
        CloseButtonText = "关闭";
        _list = ItemList.Create(_devices, "云端设备", DeviceRow, 360);
        _list.Visibility = Visibility.Collapsed;
        var content = Rows([Auto, Star, Auto], Stack(8, _status, _progress), _list, _web);
        content.RowSpacing = 8;
        Content = content;
        if (!signedIn || !bridge.SupportsFindDevices)
        {
            _status.Text = signedIn ? "当前云服务暂不支持读取设备列表。" : "请先在云盘页扫码登录小米云服务。";
            _web.Visibility = Visibility.Visible;
        }
        else
        {
            Opened += (_, _) => StartRead(null);
            PrimaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                StartRead(null);
            };
        }
        Closing += (_, _) => _ = CancelAsync();
    }

    private FrameworkElement DeviceRow(CloudFindDevice device)
    {
        var name = Heading(device.Name).Tip(device.Name);
        name.MaxLines = 2;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var status = device.Online switch { true => "在线", false => "离线", null => "在线状态未知" };
        if (device.Battery is { } battery)
        {
            status += $" · 电量 {battery.Level}%";
            if (battery.Charging is bool charging) status += charging ? "（充电中）" : "（未充电）";
            if (battery.ReportedAt is { } time) status += $" · 电量上报于 {time.ToLocalTime():yyyy/M/d HH:mm}";
        }
        var refresh = new Button
        {
            Content = Glyph("\uE72C", 16),
            Style = Ui.Style("SubtleButtonStyle")
        }.Named($"读取{device.Name}的云端状态").Tip("读取最近上报的状态").OnClick((_, _) => StartRead(device));
        return Columns(12, [Star, Auto], Stack(4, name, Detail(status)), refresh.Centered());
    }

    private void StartRead(CloudFindDevice? device)
    {
        if (_closed.IsCancellationRequested || !_reading.IsCompleted) return;
        if (device != null && !_devices.Contains(device)) return;
        _reading = ReadAsync(device);
    }

    private async Task ReadAsync(CloudFindDevice? device)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        request.CancelAfter(TimeSpan.FromSeconds(45));
        _list.IsEnabled = false;
        _progress.IsIndeterminate = true;
        _progress.Visibility = Visibility.Visible;
        _web.Visibility = Visibility.Collapsed;
        PrimaryButtonText = string.Empty;
        CloseButtonText = "取消";
        _status.Text = device == null ? "正在读取设备列表…" : "正在读取云端状态…";
        try
        {
            if (device == null)
            {
                _devices.Clear();
                var result = await _bridge.ListFindDevicesAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                foreach (var item in result.Devices) _devices.Add(item);
                var summary = _devices.Count == 0 ? "当前账号暂无可显示的设备" : $"共 {_devices.Count} 台设备";
                if (result.RestrictedCount > 0) summary += $" · {result.RestrictedCount} 台访问受限";
                if (result.InvalidCount > 0) summary += $" · {result.InvalidCount} 条记录无法识别";
                _status.Text = summary;
                PrimaryButtonText = "刷新列表";
                if (result.RestrictedCount + result.InvalidCount > 0) _web.Visibility = Visibility.Visible;
            }
            else
            {
                var updated = await _bridge.GetFindDeviceStatusAsync(device, request.Token);
                request.Token.ThrowIfCancellationRequested();
                _devices[_devices.IndexOf(device)] = updated;
                PrimaryButtonText = "刷新列表";
                _status.Text = updated.Online == null && updated.Battery == null
                    ? "云端暂未提供这台设备的状态。" : "已读取这台设备最近上报的状态。";
            }
        }
        catch (Exception) when (_closed.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (error is CloudLoginRequiredException or CloudEncryptionException { IsRoot: true })
                _devices.Clear();
            else if (device != null && error is (CloudItemAccessException or CloudEncryptionException or InvalidDataException))
                _devices.Remove(device);
            _status.Text = error switch
            {
                CloudLoginRequiredException => "云服务授权已失效，请重新扫码登录。",
                CloudItemAccessException when device != null => "无法确认这台设备的访问权限，请重新加载列表。",
                CloudItemAccessException => "当前账号无权读取设备列表，可在网页版查看。",
                CloudEncryptionException => "设备信息受保护或暂时无法确认访问权限，请在网页版查看。",
                OperationCanceledException when !request.IsCancellationRequested => "已取消读取设备信息。",
                TimeoutException or OperationCanceledException => "读取设备信息超时，请重试。",
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "请求过于频繁，请稍后重试。",
                HttpRequestException { StatusCode: not null } => "小米云服务暂时无法提供设备信息，请稍后重试。",
                HttpRequestException => "无法连接小米云服务，请检查网络后重试。",
                _ => "无法读取设备信息，请重新加载列表或在网页版查看。"
            };
            if (error is not (CloudLoginRequiredException or CloudEncryptionException { IsRoot: true }))
                PrimaryButtonText = "重新加载列表";
            _web.Visibility = Visibility.Visible;
        }
        finally
        {
            _progress.IsIndeterminate = false;
            _progress.Visibility = Visibility.Collapsed;
            _list.IsEnabled = true;
            _list.Visibility = _devices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            CloseButtonText = "关闭";
        }
    }

    private Task CancelAsync()
    {
        _devices.Clear();
        return _cancellation ??= _closed.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        using (_closed) await Task.WhenAll(CancelAsync(), _reading);
    }
}
