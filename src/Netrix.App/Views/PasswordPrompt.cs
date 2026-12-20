using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Netrix.App.Views;

/// <summary>Small modal that asks for a password (optionally twice). Returns null when cancelled.</summary>
public static class PasswordPrompt
{
    public static string? Ask(string title, string message, bool confirm, int minLength = 8)
    {
        var owner = Application.Current?.MainWindow;
        var first = new PasswordBox { Margin = new Thickness(0, 4, 0, 10) };
        var second = new PasswordBox { Margin = new Thickness(0, 4, 0, 10) };
        var error = new TextBlock { Foreground = (Brush)Application.Current!.FindResource("DangerBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 90, Style = (Style)Application.Current.FindResource("PrimaryButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Style = (Style)Application.Current.FindResource("SecondaryButton") };

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Foreground = (Brush)Application.Current.FindResource("TextBrush") });
        panel.Children.Add(new TextBlock { Text = "Password", Style = (Style)Application.Current.FindResource("FieldLabel") });
        panel.Children.Add(first);
        if (confirm)
        {
            panel.Children.Add(new TextBlock { Text = "Type it again", Style = (Style)Application.Current.FindResource("FieldLabel") });
            panel.Children.Add(second);
        }
        panel.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = title, Content = panel, Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, Owner = owner,
            Background = (Brush)Application.Current.FindResource("PanelBrush"), ShowInTaskbar = false,
        };
        string? result = null;
        ok.Click += (_, _) =>
        {
            if (first.Password.Length < minLength)
                error.Text = $"Use at least {minLength} characters.";
            else if (confirm && first.Password != second.Password)
                error.Text = "The two passwords don't match.";
            else
            {
                result = first.Password;
                window.DialogResult = true;
            }
        };
        window.Loaded += (_, _) => first.Focus();
        return window.ShowDialog() == true ? result : null;
    }
}
