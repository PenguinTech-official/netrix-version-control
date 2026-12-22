using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Netrix.App.Services;

/// <summary>Small helpers for things the OS does for us.</summary>
public static class Shell
{
    public static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static string? _copiedSecret;

    /// <summary>
    /// Copies a password, kept out of Windows' clipboard history and cloud sync, and clears it after
    /// <paramref name="clearAfter"/> (or when Netrix closes). False when another app is holding the clipboard.
    /// </summary>
    public static bool CopySecret(string text, TimeSpan clearAfter)
    {
        var data = new DataObject();
        data.SetText(text);
        // Windows reads these formats: https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats
        foreach (var format in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            data.SetData(format, new System.IO.MemoryStream(new byte[4]));
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (System.Runtime.InteropServices.COMException) { return false; }

        _copiedSecret = text;
        var timer = new DispatcherTimer { Interval = clearAfter };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_copiedSecret == text) ClearSecret();
        };
        timer.Start();
        return true;
    }

    /// <summary>Takes the last copied password off the clipboard, if it's still there.</summary>
    public static void ClearSecret()
    {
        if (_copiedSecret is not { } secret) return;
        _copiedSecret = null;
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() == secret) Clipboard.Clear();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Clipboard busy in another app; leave it.
        }
    }

    public static bool Copy(string text)
    {
        try { Clipboard.SetDataObject(text, copy: true); return true; }
        catch (System.Runtime.InteropServices.COMException) { return false; } // busy in another app
    }

    /// <summary>Starts a Windows program (mstsc, cmd…) with arguments; failures are ignored.</summary>
    public static void Run(string file, string arguments)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
