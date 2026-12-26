using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private Action<TransferItemViewModel, CancellationToken> BindRecordNavigation(
        ListView list, TextBox search, ComboBox direction, ComboBox result, Action apply)
    {
        (Guid Id, CancellationToken Token)? pending = null;
        list.Loaded += (_, _) =>
        {
            if (pending is not { } request) return;
            pending = null;
            if (!request.Token.IsCancellationRequested &&
                model.Transfers.FirstOrDefault(item => item.Id == request.Id) is { } record &&
                model.IsCurrentTransfer(record)) Reveal(record);
        };
        return (item, token) =>
        {
            if (token.IsCancellationRequested || !model.IsCurrentTransfer(item)) return;
            pending = null;
            // 先应用尚在等待防抖的查询。只有筛选挡住目标时才重置筛选。
            apply();
            if (!list.Items.Contains(item))
            {
                search.Text = "";
                direction.SelectedIndex = result.SelectedIndex = 0;
                apply();
            }
            if (list.IsLoaded) Reveal(item);
            else pending = (item.Id, token);
        };

        void Reveal(TransferItemViewModel item)
        {
            item.DetailsExpanded = true;
            list.UpdateLayout();
            list.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
            list.UpdateLayout();
            if (list.ContainerFromItem(item) is ListViewItem { Content: Expander row })
            {
                row.IsExpanded = true;
                row.Focus(FocusState.Programmatic);
            }
        }
    }
}
