using System.Globalization;
using System.Windows.Data;

namespace PsApp.Windows;

public sealed class VideoHeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double width ? Math.Max(220, width * 9 / 16) : 220d;

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
