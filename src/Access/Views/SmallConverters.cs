using System.Globalization;
using System.Windows.Data;

namespace Access.Views;

public sealed class Not : IValueConverter
{
    public static readonly Not Instance = new();
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is not true;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => v is not true;
}

/// <summary>Two-way bridge between an int property and a RadioButton: checked when value == ConverterParameter.</summary>
public sealed class IntEquals : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is int i && int.TryParse(p as string, out var n) && i == n;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) =>
        v is true && int.TryParse(p as string, out var n) ? n : Binding.DoNothing;
}
