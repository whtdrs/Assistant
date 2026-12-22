using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Assistant.Services;

namespace Assistant;

/// <summary>
/// Formats provider-supplied server names for display. Binding directly to Name
/// keeps the source record unchanged while ensuring the country token is removed
/// in the actual WPF item template.
/// </summary>
public sealed class VpnServerDisplayNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string name
            ? VpnServerCountry.GetDisplayName(name)
            : DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
