using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Views;

internal static class LocalRingView
{
    internal const string StopLabel = "停止本机响铃";

    internal static void StopFromTray(MainViewModel owner)
    {
        // 托盘没有选中设备的概念，响铃的可能是后台的另一张设备卡。
        foreach (var card in owner.DeviceCards) card.StopLocalRing();
    }

    internal static Button? StopButton(MainViewModel owner, DeviceViewModel? model)
    {
        if (model == null) return null;
        return new Button { Content = StopLabel }
            .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
            .VisibleWhen(model, nameof(model.IsLocalRinging))
            .OnClick((_, _) =>
            {
                if (owner.CurrentDevice == model) model.StopLocalRing();
            });
    }
}
