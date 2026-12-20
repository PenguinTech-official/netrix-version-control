using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Netrix.Core.Models;

namespace Netrix.App.Views;

/// <summary>Stroke icon (24×24) and tint for each device type, used in the scanner list.</summary>
public sealed class KindIcon : IValueConverter
{
    private static readonly Dictionary<DeviceKind, Geometry> Icons = new()
    {
        [DeviceKind.IpCamera] = Parse("M3,7 H15 V14 H3 Z M15,9 L20,7 V14 L15,12 M7,14 V18 H11"),
        [DeviceKind.Nvr] = Parse("M3,7 H21 V17 H3 Z M6.5,12 H6.6 M9.5,12 H9.6 M13.5,12 H18"),
        [DeviceKind.Dvr] = Parse("M3,7 H21 V17 H3 Z M6,10.5 H10 M6,13.5 H10 M15,12 A2,2 0 1 0 19,12 A2,2 0 1 0 15,12"),
        [DeviceKind.Biometric] = Parse("M12,11 V14 M8,9 A4,4 0 0 1 16,9 V13 M5,10 A7,7 0 0 1 19,10 V13 M9,13 V15 A3,3 0 0 0 15,15"),
        [DeviceKind.Firewall] = Parse("M3,5 H21 V19 H3 Z M3,9.7 H21 M3,14.3 H21 M9,5 V9.7 M15,9.7 V14.3 M9,14.3 V19"),
        [DeviceKind.Router] = Parse("M3,13 H21 V19 H3 Z M7,16 H7.1 M10.5,16 H10.6 M8,13 L5.5,7 M16,13 L18.5,7"),
        [DeviceKind.Switch] = Parse("M2,8 H22 V16 H2 Z M5.5,12 H7 M9,12 H10.5 M12.5,12 H14 M16,12 H17.5"),
        [DeviceKind.AccessPoint] = Parse("M2,9 A15,15 0 0 1 22,9 M5,13 A10,10 0 0 1 19,13 M8.5,16.5 A5,5 0 0 1 15.5,16.5 M12,20 V20.1"),
        [DeviceKind.AlarmPanel] = Parse("M12,3 L20,6 V12 C20,17 16.5,20 12,21 C7.5,20 4,17 4,12 V6 Z M9,12 L11,14 L15,10"),
        [DeviceKind.IotDevice] = Parse("M5,3 H19 V21 H5 Z M9,8 H15 V16 H9 Z M12,10.5 V12.5"),
        [DeviceKind.Computer] = Parse("M3,4 H21 V15 H3 Z M8,20 H16 M12,15 V20"),
        [DeviceKind.Printer] = Parse("M6,9 V3 H18 V9 M6,17 H4 V9 H20 V17 H18 M6,14 H18 V21 H6 Z"),
    };
    private static readonly Geometry Unknown = Parse("M3,12 A9,9 0 1 0 21,12 A9,9 0 1 0 3,12 M9.5,9.5 A2.5,2.5 0 1 1 12,12 V13.5 M12,16.5 V16.6");

    private static Geometry Parse(string d)
    {
        var g = Geometry.Parse(d);
        g.Freeze();
        return g;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DeviceKind k && Icons.TryGetValue(k, out var g) ? g : Unknown;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Tint by family, same colours as the dashboard tiles: video = green, access = violet, alarm/IoT = orange, network gear = teal, computers = blue, rest = grey.</summary>
public sealed class KindTint : IValueConverter
{
    private static readonly SolidColorBrush Video = Make("#16A34A"), Access = Make("#7C5CE6"), Alarm = Make("#EA8A1A"),
        Network = Make("#0E9FA8"), Computer = Make("#2F6FE4"), Other = Make("#7A889C");

    private static SolidColorBrush Make(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var brush = value switch
        {
            DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr => Video,
            DeviceKind.Biometric => Access,
            DeviceKind.AlarmPanel or DeviceKind.IotDevice => Alarm,
            DeviceKind.Firewall or DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint => Network,
            DeviceKind.Computer => Computer,
            _ => Other,
        };
        if (parameter as string != "bg") return brush;
        var c = brush.Color;
        var bg = new SolidColorBrush(Color.FromArgb(0x1C, c.R, c.G, c.B));
        bg.Freeze();
        return bg;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
