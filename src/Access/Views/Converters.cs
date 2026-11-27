using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Access.Views;

/// <summary>true → Visible (or Collapsed when ConverterParameter="invert"). Strings: non-empty → Visible. "tabN": int == N.</summary>
public sealed class VisibleIf : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        bool on = value switch { bool b => b, string s => s.Length > 0, null => false, _ => true };
        if (p as string == "invert") on = !on;
        // "tabN": visible when an int value equals N (Troubleshoot panel tabs).
        else if (p is string ps && ps.StartsWith("tab") && int.TryParse(ps.AsSpan(3), out var n)) on = value is int i && i == n;
        return on ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Maps a small integer level to a brush (status dot, ping colour).</summary>
public sealed class LevelBrush : IValueConverter
{
    static readonly Brush Grey = Freeze(0x5A, 0x5A, 0x62), Green = Freeze(0x5C, 0xD6, 0x8D), Amber = Freeze(0xE9, 0xB4, 0x4C), Red = Freeze(0xF0, 0x71, 0x6E), Blue = Freeze(0x7C, 0x8F, 0xD6);
    static Brush Freeze(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var lvl = value switch { int i => i, string str when int.TryParse(str, out var n) => n, _ => 0 };
        return p as string == "ping"
            ? lvl switch { 1 => Green, 2 => Amber, 3 => Red, _ => Grey }
            : lvl switch { 1 => Blue, 2 => Green, 3 => Amber, 4 => Red, _ => Grey };   // status: off / working / connected / blocked / not protected
    }
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}
