using System.Globalization;
using System.Windows.Data;
using Flags.Icons;

namespace Assistant;

public sealed class CountryCodeToLipisFlagConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string code &&
            Enum.TryParse<LipisFlag>(code, ignoreCase: true, out var flag) &&
            flag != LipisFlag.None)
        {
            return flag;
        }

        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
