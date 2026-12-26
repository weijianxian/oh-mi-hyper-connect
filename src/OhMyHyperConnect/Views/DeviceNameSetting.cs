using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DeviceNameSetting
{
    private readonly IDeviceNameStore _store;
    private readonly Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> _showDialog;
    private readonly CancellationToken _lifetime;
    private readonly Button _edit = new() { Content = "更改", IsEnabled = false };
    private readonly TextBlock _name = Detail("正在读取…");
    private readonly TextBlock _feedback = Detail().Live();
    private LocalDeviceName? _current;
    private string? _draft;

    internal Border View { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal DeviceNameSetting(IDeviceNameStore store,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken lifetime)
    {
        _store = store;
        _showDialog = showDialog;
        _lifetime = lifetime;
        _name.IsTextSelectionEnabled = true;
        _name.TextTrimming = TextTrimming.CharacterEllipsis;
        _name.MaxLines = 1;
        _feedback.Visibility = Visibility.Collapsed;
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uE7F4", 22),
            Stack(3, new TextBlock { Text = "本机名称", TextWrapping = TextWrapping.Wrap },
                _name, _feedback).Centered(),
            _edit.Named("更改本机名称").OnClick(LoadOrEdit).Centered()));
        View.Loaded += LoadOrEdit;
    }

    private void LoadOrEdit(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, View)) View.Loaded -= LoadOrEdit;
        if (_lifetime.IsCancellationRequested || !Pending.IsCompleted) return;
        Pending = LoadOrEditAsync(_current);
    }

    private async Task LoadOrEditAsync(LocalDeviceName? current)
    {
        _edit.IsEnabled = false;
        var failure = "无法读取本机名称，请重试。";
        var message = "";
        try
        {
            LocalDeviceName next;
            if (current == null)
            {
                next = await Task.Run(() => _store.LoadDeviceNameAsync(_lifetime), _lifetime);
                if (next.ReadFailed) message = "无法读取已保存的名称，暂时使用默认名称。";
            }
            else
            {
                failure = "无法打开本机名称设置，请重试。";
                var input = new TextBox
                {
                    Header = "手机上显示的电脑名称", Text = _draft ?? current.DisplayName,
                    MaxLength = LocalDeviceName.MaxUtf8Bytes,
                    IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
                };
                var result = await _showDialog(CreateDialog(current, input), _lifetime);
                _draft = null;
                if (result == ContentDialogResult.None || _lifetime.IsCancellationRequested) return;

                var custom = result == ContentDialogResult.Primary ? input.Text : null;
                if (custom != null && LocalDeviceName.ValidationError(custom) is { } error)
                {
                    Feedback(error);
                    return;
                }
                _draft = custom?.Trim();
                failure = "本机名称保存失败，请检查应用数据目录的写入权限后重试。";
                Feedback("正在保存…");
                next = await Task.Run(() => _store.SaveDeviceNameAsync(custom, _lifetime), _lifetime);
                message = custom == null ? "已恢复默认名称，下次连接时生效。" : "已保存，下次连接时生效。";
            }
            if (_lifetime.IsCancellationRequested) return;
            _current = next;
            _draft = null;
            _name.Text = next.DisplayName;
            _name.Tip(next.DisplayName);
            _edit.Content = "更改";
            _edit.Named("更改本机名称");
            Feedback(message);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_lifetime.IsCancellationRequested) return;
            if (current == null)
            {
                _name.Text = "读取失败";
                _edit.Content = "重试";
                _edit.Named("重新读取本机名称");
            }
            Feedback(failure);
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested)
            {
                _edit.IsEnabled = true;
                if (current != null && View.IsLoaded) _edit.Focus(FocusState.Programmatic);
            }
        }
    }

    private static ContentDialog CreateDialog(LocalDeviceName current, TextBox input)
    {
        var hint = Detail().Live();
        var dialog = new ContentDialog
        {
            Title = "更改本机名称",
            Content = Stack(8, input, hint, Detail($"默认名称为“{current.DefaultName}”。"),
                Detail("下次连接时，电脑会在验证对方身份前发送本机名称。")),
            PrimaryButtonText = "保存",
            SecondaryButtonText = "恢复默认",
            IsSecondaryButtonEnabled = current.CustomName != null || current.ReadFailed,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        input.Loaded += (_, _) => input.SelectAll();
        input.TextChanged += (_, _) => Validate();
        Validate();
        return dialog;

        void Validate()
        {
            var value = input.Text;
            var error = LocalDeviceName.ValidationError(value);
            dialog.IsPrimaryButtonEnabled = error == null && value.Trim() != current.DisplayName;
            hint.Text = error ??
                $"{Encoding.UTF8.GetByteCount(value.AsSpan().Trim())} / {LocalDeviceName.MaxUtf8Bytes} 字节（UTF-8）";
        }
    }

    private void Feedback(string message)
    {
        _feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _feedback.Text = message;
    }
}
