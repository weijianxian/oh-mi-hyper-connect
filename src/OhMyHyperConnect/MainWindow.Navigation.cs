using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private bool ShowTopMenuButton(NavigationViewDisplayMode mode, bool isPaneOpen) =>
        mode == NavigationViewDisplayMode.Minimal && !isPaneOpen;

    private string PaneToggleLabel(bool isPaneOpen) => isPaneOpen ? "折叠侧栏" : "展开侧栏";

    private void TogglePane_Click(object sender, RoutedEventArgs args) =>
        ShellNavigation.IsPaneOpen = !ShellNavigation.IsPaneOpen;

    private void ShellNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem selected)
        {
            return;
        }

        PageTitle.Text = selected.Content.ToString();
        TransferPage.Visibility = selected == TransferItem ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = selected == HistoryItem ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = selected == SettingsItem ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = selected == SettingsItem ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Profile_Click(object sender, RoutedEventArgs args) => NavigateTo(SettingsItem, AccountCard);

    private void ShowHistory_Click(object sender, RoutedEventArgs args) => NavigateTo(HistoryItem);

    private void NavigateTo(NavigationViewItem page, FrameworkElement? section = null)
    {
        if (!page.IsSelected)
        {
            ShellNavigation.SelectedItem = page;
        }
        if (ShellNavigation.DisplayMode != NavigationViewDisplayMode.Expanded)
        {
            ShellNavigation.IsPaneOpen = false;
        }

        if (section == AccountCard)
        {
            SettingsPage.ChangeView(null, 0, null, disableAnimation: true);
        }
        else if (section is not null)
        {
            // 用托管回调等待页面切换，避免 WinRT 把控件本身当成调度委托。
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closing && page.IsSelected && section.IsLoaded)
                {
                    section.StartBringIntoView();
                }
            });
        }
    }
}
