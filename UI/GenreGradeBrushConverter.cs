using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Agnia;

public sealed class GenreGradeBrushConverter : IValueConverter
{
    private static readonly Brush Positive = CreateBrush(0x7E, 0xBF, 0x91);
    private static readonly Brush Negative = CreateBrush(0xD4, 0x90, 0x8D);
    private static readonly Brush Neutral = CreateBrush(0x94, 0x9E, 0x99);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        double grade when grade > 0 => Positive,
        double grade when grade < 0 => Negative,
        _ => Neutral
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
