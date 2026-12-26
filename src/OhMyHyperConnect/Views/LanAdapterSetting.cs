using System.Net.NetworkInformation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class LanAdapterSetting
{
    private readonly ILanAdapterStore _store;
    private readonly CancellationToken _lifetime;
    private readonly ComboBox _adapters = new()
    {
        MinWidth = 0,
        IsEnabled = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly Button _refresh = new() { Content = Glyph("\uE72C", 16) };
    private readonly TextBlock _feedback = Detail().Live();
    private LanAdapterSettings? _current;
    private bool _refreshRequested;

    internal Border View { get; }
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal LanAdapterSetting(ILanAdapterStore store, CancellationToken lifetime)
    {
        _store = store;
        _lifetime = lifetime;
        const string label = "局域网网卡";
        const string refresh = "刷新网卡列表";
        View = Card(Columns(16, [Auto, Star], Glyph("\uE968", 22),
            Stack(8, new TextBlock { Text = label },
                Columns(8, [Star, Auto], _adapters.Named(label), _refresh.Named(refresh).Tip(refresh)),
                _feedback)));
        var dispatcher = View.DispatcherQueue;
        View.Loaded += (_, _) =>
        {
            NetworkChange.NetworkAddressChanged += AddressChanged;
            Refresh();
        };
        View.Unloaded += (_, _) => NetworkChange.NetworkAddressChanged -= AddressChanged;
        _refresh.Click += (_, _) => Refresh();
        _adapters.SelectionChanged += (_, _) =>
        {
            if (!_adapters.IsEnabled || _lifetime.IsCancellationRequested || !Pending.IsCompleted ||
                _adapters.SelectedItem is not ComboBoxItem { IsEnabled: true } item) return;
            var id = item.Tag as string;
            if (_current is { ReadFailed: false } current &&
                string.Equals(current.SelectedId, id, StringComparison.OrdinalIgnoreCase)) return;
            Pending = UpdateAsync(save: true, id);
        };

        void AddressChanged(object? sender, EventArgs args)
        {
            if (!_lifetime.IsCancellationRequested) dispatcher.TryEnqueue(Refresh);
        }
    }

    private void Refresh()
    {
        if (_lifetime.IsCancellationRequested || !View.IsLoaded) return;
        if (!Pending.IsCompleted)
        {
            _refreshRequested = true;
            return;
        }
        Pending = UpdateAsync(save: false, null);
    }

    private async Task UpdateAsync(bool save, string? id)
    {
        _refresh.IsEnabled = _adapters.IsEnabled = false;
        _feedback.Text = save ? "正在保存…" : "正在读取网卡…";
        try
        {
            var next = await Task.Run(() => save
                ? _store.SaveLanAdapterAsync(id, _lifetime)
                : _store.LoadLanAdaptersAsync(_lifetime), _lifetime);
            if (_lifetime.IsCancellationRequested) return;
            _current = next;
            Show(next, save ? "已保存，下次发现设备和新建连接时生效。" : "用于发现设备和新建局域网连接。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_lifetime.IsCancellationRequested) return;
            if (_current != null) Show(_current, "");
            _feedback.Text = error is LanAdapterException ? error.Message : save
                ? "网卡设置保存失败，请检查应用数据目录的写入权限后重试。"
                : "无法读取网卡列表，请刷新重试。";
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested)
            {
                _adapters.IsEnabled = _current != null;
                _refresh.IsEnabled = true;
                if (_refreshRequested)
                {
                    _refreshRequested = false;
                    View.DispatcherQueue.TryEnqueue(Refresh);
                }
            }
        }
    }

    private void Show(LanAdapterSettings settings, string message)
    {
        _adapters.Items.Clear();
        var automatic = new ComboBoxItem { Content = "自动选择" };
        _adapters.Items.Add(automatic);
        ComboBoxItem? selected = settings.SelectedId == null && !settings.ReadFailed ? automatic : null;
        foreach (var adapter in settings.Available)
        {
            var label = $"{adapter.Name} · {adapter.Addresses}";
            var item = new ComboBoxItem { Content = label, Tag = adapter.Id }.Tip(label);
            _adapters.Items.Add(item);
            if (string.Equals(settings.SelectedId, adapter.Id, StringComparison.OrdinalIgnoreCase)) selected = item;
        }
        if (selected == null)
        {
            _adapters.PlaceholderText = settings.ReadFailed ? "设置读取失败" : "所选网卡不可用";
            message = settings.ReadFailed ? "请重新选择网卡或恢复自动选择。"
                : "请重新连接网卡后刷新，或改为自动选择。";
        }
        else if (settings.Available.Count == 0)
            message = "请连接以太网或无线局域网后刷新。";
        _adapters.SelectedItem = selected;
        _adapters.Tip(selected?.Content as string ?? _adapters.PlaceholderText);
        _feedback.Text = message;
    }
}
