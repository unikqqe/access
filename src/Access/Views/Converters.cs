using System.Globalization;
using System.Windows;
using System.Windows.Data;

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
