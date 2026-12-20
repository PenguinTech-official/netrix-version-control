using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Netrix.App.Services;

/// <summary>Small helpers for things the OS does for us.</summary>
public static class Shell
{
    public static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    /// <summary>Copies text and clears the clipboard after <paramref name="clearAfter"/> if it still holds it.</summary>
    public static void CopySecret(string text, TimeSpan clearAfter)
    {
        Clipboard.SetText(text);
        var timer = new DispatcherTimer { Interval = clearAfter };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                if (Clipboard.ContainsText() && Clipboard.GetText() == text) Clipboard.Clear();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Clipboard busy in another app; leave it.
            }
        };
        timer.Start();
    }

    public static void Copy(string text) => Clipboard.SetText(text);

    /// <summary>Starts a Windows program (mstsc, cmd…) with arguments; failures are ignored.</summary>
    public static void Run(string file, string arguments)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
