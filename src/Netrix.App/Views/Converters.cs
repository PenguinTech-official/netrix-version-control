using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Netrix.App.Views;

/// <summary>true → Visible (or Collapsed when Invert).</summary>
public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value is true) ^ Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>null / empty string / zero → Collapsed (or the reverse when Invert).</summary>
public sealed class NullToCollapsed : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        (value is null || value is string { Length: 0 } || value is 0) ^ Invert ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>DeviceKind → friendly label.</summary>
public sealed class DeviceKindLabel : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Netrix.Core.Models.DeviceKind k ? Netrix.App.ViewModels.DeviceRow.KindLabel(k) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible when the value's text equals the converter parameter (for section panels).</summary>
public sealed class EqualsToVisible : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Megabytes → "3.6 TB" / "931 GB".</summary>
public sealed class MegabytesText : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        long mb when mb >= 1024 * 1024 => $"{mb / 1048576.0:0.0} TB",
        long mb when mb >= 1024 => $"{mb / 1024.0:0} GB",
        long mb => $"{mb} MB",
        _ => "—",
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Boolean negation.</summary>
public sealed class Not : IValueConverter
{
    public static Not Instance { get; } = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>Compares a value to the converter parameter (for "selected filter" buttons).</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        Equals(value?.ToString(), parameter?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
