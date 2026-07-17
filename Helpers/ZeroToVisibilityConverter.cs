using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PixelWatch.Helpers;

/// <summary>정수 값이 0이면 Visible, 그 외에는 Collapsed (빈 목록 안내문용).</summary>
public sealed class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        int n = value switch
        {
            int i => i,
            _ => value is null ? 0 : 1,
        };
        return n == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
