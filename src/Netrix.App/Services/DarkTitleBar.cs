using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Netrix.App.Services;

/// <summary>Asks Windows 10 (20H1+) / 11 to draw the window's title bar in dark mode.</summary>
public static partial class DarkTitleBar
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var enabled = 1;
        // Ignore failures: older Windows builds simply keep the light title bar.
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
    }
}
