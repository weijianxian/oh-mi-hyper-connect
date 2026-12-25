using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class DeviceViewModel(TransferDevice device, DeviceSession session)
    : ObservableObject, IAsyncDisposable
{
    private const string ClipboardDescription = "在两台设备间同步新复制的文本";
    private bool _clipboardEnabled;
    private Task _clipboardWork = Task.CompletedTask;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceName))]
    public partial TransferDevice Device { get; internal set; } = device;

    public string DeviceName => Device.Name;

    [ObservableProperty]
    public partial string ClipboardStatus { get; private set; } = ClipboardDescription;

    [ObservableProperty]
    public partial bool CanToggleClipboard { get; private set; } = true;

    public bool ClipboardEnabled
    {
        get => _clipboardEnabled;
        set
        {
            if (_disposed || !CanToggleClipboard || !SetProperty(ref _clipboardEnabled, value)) return;
            if (value)
            {
                _clipboardWork = SyncClipboardAsync();
            }
            else
            {
                CanToggleClipboard = false;
                ClipboardStatus = "正在停止…";
                session.StopClipboard();
            }
        }
    }

    private async Task SyncClipboardAsync()
    {
        ClipboardStatus = "正在连接…";
        var error = await session.StartClipboardAsync(() => ClipboardStatus = "正在双向同步文本");
        SetProperty(ref _clipboardEnabled, false, nameof(ClipboardEnabled));
        ClipboardStatus = error ?? ClipboardDescription;
        CanToggleClipboard = !_disposed;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        CanToggleClipboard = false;
        await session.DisposeAsync();
        await _clipboardWork;
    }
}
