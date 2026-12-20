using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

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

/// <summary>
/// Draws a ping history (list of ms, null = no reply) as a 100×20 sparkline.
/// ConverterParameter "line" gives the latency line, "miss" gives a bar for each missed reply.
/// </summary>
public sealed class Sparkline : IValueConverter
{
    private const double W = 100, H = 20;

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not IReadOnlyList<int?> history || history.Count == 0) return Geometry.Empty;
        var step = W / Math.Max(1, Netrix.Discovery.Monitoring.MonitoredHost.HistoryLength - 1);
        var x0 = W - (history.Count - 1) * step;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            if (parameter as string == "miss")
            {
                for (var i = 0; i < history.Count; i++)
                {
                    if (history[i] is not null) continue;
                    var x = x0 + i * step;
                    ctx.BeginFigure(new Point(x, 2), false, false);
                    ctx.LineTo(new Point(x, H), true, false);
                }
            }
            else
            {
                var max = Math.Max(20, history.Max(v => v ?? 0));
                var open = false;
                for (var i = 0; i < history.Count; i++)
                {
                    if (history[i] is not { } ms) { open = false; continue; }
                    var p = new Point(x0 + i * step, H - 1 - (H - 3) * Math.Min(ms, max) / max);
                    if (!open) { ctx.BeginFigure(p, false, false); open = true; }
                    else ctx.LineTo(p, true, true);
                }
            }
        }
        g.Freeze();
        return g;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Arc for a progress ring: value = percent (0–100, null = empty), drawn clockwise from the top in a 100×100 box (radius 44).</summary>
public sealed class RingArc : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double p || p <= 0) return Geometry.Empty;
        p = Math.Min(p, 99.99);
        const double c = 50, r = 44;
        var a = p / 100 * 2 * Math.PI;
        var end = new Point(c + r * Math.Sin(a), c - r * Math.Cos(a));
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(c, c - r), false, false);
            ctx.ArcTo(end, new Size(r, r), 0, p > 50, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
