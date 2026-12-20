using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Netrix.App.Views;

/// <summary>Small themed popup that asks for a password (optionally twice). Returns null when cancelled.</summary>
public static class PasswordPrompt
{
    public static string? Ask(string title, string message, bool confirm, int minLength = 8)
    {
        var app = Application.Current!;
        var first = new PasswordBox { Margin = new Thickness(0, 0, 0, 8) };
        var second = new PasswordBox { Margin = new Thickness(0, 0, 0, 8) };
        var error = new TextBlock { Foreground = (Brush)app.FindResource("DangerTextBrush"), TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        AutomationName(first, "Password");
        AutomationName(second, "Type the password again");

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Password", Style = (Style)app.FindResource("FieldLabel") });
        panel.Children.Add(first);
        if (confirm)
        {
            panel.Children.Add(new TextBlock { Text = "Type it again", Style = (Style)app.FindResource("FieldLabel") });
            panel.Children.Add(second);
        }
        panel.Children.Add(error);

        string? result = null;
        var ok = Dialog.Run(title, message, DialogKind.Question, panel, "OK", "Cancel", () =>
        {
            if (first.Password.Length < minLength) { error.Text = $"Use at least {minLength} characters."; return false; }
            if (confirm && first.Password != second.Password) { error.Text = "The two passwords don't match."; return false; }
            result = first.Password;
            return true;
        }, first);
        return ok ? result : null;
    }

    private static void AutomationName(DependencyObject d, string name) => System.Windows.Automation.AutomationProperties.SetName(d, name);
}
