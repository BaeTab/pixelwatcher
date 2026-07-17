using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PixelWatch.Helpers;

/// <summary>값이 null이면 Visible, null이 아니면 Collapsed (플레이스홀더 표시용).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
