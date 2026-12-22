using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Flags.Icons;

namespace Assistant;

public sealed class CountryCodeToLipisFlagConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string countryCode &&
            Enum.TryParse(countryCode.Trim(), ignoreCase: true, out LipisFlag flag) &&
            Enum.IsDefined(flag))
        {
            return flag;
        }

        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
