using Avalonia.Media;
using Microsoft.UI.Xaml;

namespace Easy4K.Imagination.Compat;

/// <summary>WinUI 的 Visibility → Avalonia 的 IsVisible（bool）。</summary>
public sealed class VisibilityToBoolConverter : global::Avalonia.Data.Converters.IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is Visibility v && v == Visibility.Visible;

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>取反（部分控件的 IsEnabled 与 VM 属性方向相反）。</summary>
public sealed class InverseBoolConverter : global::Avalonia.Data.Converters.IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is not true;

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is not true;
}

/// <summary>主题里的颜色字符串 → IBrush（用于代码侧临时着色）。</summary>
public static class BrushHelper
{
    public static IBrush FromArgb(byte a, byte r, byte g, byte b)
        => new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
}

/// <summary>WinUI 的 SolidColorBrush（只带颜色）→ Avalonia IBrush。</summary>
public sealed class WinUiBrushConverter : global::Avalonia.Data.Converters.IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (value is Microsoft.UI.Xaml.Media.SolidColorBrush b)
        {
            return new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(
                Color.FromArgb(b.Color.A, b.Color.R, b.Color.G, b.Color.B));
        }
        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
