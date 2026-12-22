using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Assistant.Services;
using Flags.Icons;

namespace Assistant;

/// <summary>
/// Formats provider-supplied server names for display without changing persisted names.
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

/// <summary>
/// Converts an ISO 3166-1 alpha-2 country code into a bundled rectangular Lipis flag.
/// The icon package embeds the artwork, so rendering never depends on network access.
/// </summary>
public sealed class VpnCountryCodeToLipisFlagConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string code ||
            code.Trim().Length != 2 ||
            string.IsNullOrEmpty(VpnServerCountry.GetFlag(code.Trim())) ||
            !Enum.TryParse<LipisFlag>(code.Trim(), ignoreCase: true, out var flag) ||
            !Enum.IsDefined(flag))
        {
            return DependencyProperty.UnsetValue;
        }

        return flag;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
