using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Dialogs;

public sealed partial class ReceiveDialog : ContentDialog
{
    public ReceiveDialog(TransferSnapshot offer, string destination)
    {
        SenderName = $"来自 {offer.Device.Name}";
        Files = offer.Files.Select(file => new FileItem(file)).ToArray();
        Summary = FileItem.Summary(Files);
        Destination = destination;
        InitializeComponent();
    }

    public string SenderName { get; }
    public FileItem[] Files { get; }
    public string Summary { get; }
    public string Destination { get; }
}
