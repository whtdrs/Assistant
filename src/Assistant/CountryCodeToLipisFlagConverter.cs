using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Flags.Icons;

namespace Assistant;

public sealed class CountryCodeToLipisFlagConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string countryCode)
        {
            return DependencyProperty.UnsetValue;
        }

        var normalizedCode = countryCode.Trim().ToUpperInvariant();

        // LipisFlag defines XX as an "unknown country" placeholder. It is a
        // valid enum member, but must never be rendered as a real country flag.
        if (normalizedCode.Length != 2 ||
            normalizedCode == "XX" ||
            normalizedCode.Any(character => character is < 'A' or > 'Z') ||
            !Enum.TryParse(normalizedCode, ignoreCase: false, out LipisFlag flag) ||
            !Enum.IsDefined(flag))
        {
            return DependencyProperty.UnsetValue;
        }

        return flag;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
