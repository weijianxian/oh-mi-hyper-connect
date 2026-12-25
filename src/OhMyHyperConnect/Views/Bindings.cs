using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace OhMyHyperConnect.Views;

internal static partial class Bindings
{
    internal static T Bind<T>(this T element, DependencyProperty target, object source, string property,
        BindingMode mode = BindingMode.OneWay) where T : FrameworkElement
    {
        element.SetBinding(target, new Binding
        {
            Source = source,
            Path = new PropertyPath(property),
            Mode = mode
        });
        return element;
    }

    internal static T VisibleWhen<T>(this T element, object source, string property) where T : FrameworkElement
    {
        element.SetBinding(UIElement.VisibilityProperty, new Binding
        {
            Source = source,
            Path = new PropertyPath(property),
            Mode = BindingMode.OneWay,
            Converter = new VisibilityConverter()
        });
        return element;
    }

    private sealed partial class VisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is true ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }
}
