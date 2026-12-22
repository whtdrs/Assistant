using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Assistant.Services;
using Flags.Icons;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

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
/// Converts a supported ISO country code directly into a WPF DrawingImage.
/// This bypasses the third-party templated control and renders the package's
/// embedded Lipis SVG through SharpVectors, with no network or disk dependency.
/// </summary>
public sealed class VpnCountryCodeToLipisImageSourceConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, ImageSource> ImageCache =
        new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string rawCode)
            return DependencyProperty.UnsetValue;

        var code = rawCode.Trim().ToUpperInvariant();
        if (code.Length != 2 ||
            string.IsNullOrEmpty(VpnServerCountry.GetFlag(code)) ||
            !Enum.TryParse<LipisFlag>(code, ignoreCase: false, out var flag) ||
            !Enum.IsDefined(flag))
        {
            return DependencyProperty.UnsetValue;
        }

        return ImageCache.GetOrAdd(code, _ => CreateImageSource(flag));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static ImageSource CreateImageSource(LipisFlag flag)
    {
        using var stream = FlagAssetLoader.OpenStream(flag)
            ?? throw new InvalidOperationException($"Embedded Lipis flag asset '{flag}' was not found.");

        var settings = new WpfDrawingSettings
        {
            IncludeRuntime = false,
            TextAsGeometry = false
        };

        using var reader = new FileSvgReader(settings);
        var drawing = reader.Read(stream)
            ?? throw new InvalidOperationException($"Embedded Lipis flag asset '{flag}' could not be rendered.");

        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}