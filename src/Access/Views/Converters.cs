using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Access.Views;

/// <summary>true → Visible (or Collapsed when ConverterParameter="invert"). Strings: non-empty → Visible.</summary>
public sealed class VisibleIf : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        bool on = value switch { bool b => b, string s => s.Length > 0, null => false, _ => true };
        if (p as string == "invert") on = !on;
        return on ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Maps a small integer level to a brush (status dot, ping colour).</summary>
public sealed class LevelBrush : IValueConverter
{
    static readonly Brush Grey = Freeze(0x6B, 0x77, 0x85), Green = Freeze(0x3D, 0xDC, 0x84), Amber = Freeze(0xF5, 0xB7, 0x31), Red = Freeze(0xF2, 0x5F, 0x5C), Blue = Freeze(0x5A, 0xA9, 0xF5);
    static Brush Freeze(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var lvl = value is int i ? i : 0;
        return p as string == "ping"
            ? lvl switch { 1 => Green, 2 => Amber, 3 => Red, _ => Grey }
            : lvl switch { 1 => Blue, 2 => Green, 3 => Amber, 4 => Red, _ => Grey };   // status: off / working / connected / blocked / not protected
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}
