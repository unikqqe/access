using System.Globalization;
using System.Windows.Data;

namespace Access.Views;

public sealed class Not : IValueConverter
{
    public static readonly Not Instance = new();
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is not true;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => v is not true;
}

/// <summary>Width minus a constant, so tree rows stretch with the window.</summary>
public sealed class Minus : IValueConverter
{
    public static readonly Minus By60 = new(60), By80 = new(80);
    readonly double _n;
    Minus(double n) => _n = n;
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is double d ? Math.Max(0, d - _n) : 0d;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}
