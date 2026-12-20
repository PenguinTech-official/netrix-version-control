using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Netrix.App.Views;

public enum DialogKind { Info, Success, Warning, Danger, Question }

/// <summary>
/// Themed popups that replace the Windows message box: a white card with a coloured icon,
/// a dimmed app behind it and a short pop-in. Esc cancels, Enter confirms.
/// </summary>
public static class Dialog
{
    /// <summary>Message with a single button.</summary>
    public static void Show(string title, string message, DialogKind kind = DialogKind.Info, string okText = "OK") =>
        Run(title, message, kind, null, okText, null);

    /// <summary>Asks to go ahead; true when the user picks <paramref name="okText"/>.</summary>
    public static bool Confirm(string title, string message, string okText = "OK", DialogKind kind = DialogKind.Warning, string cancelText = "Cancel") =>
        Run(title, message, kind, null, okText, cancelText);

    /// <summary>
    /// Shows the card with optional extra content under the message. <paramref name="validate"/> runs on OK and
    /// keeps the dialog open when it returns false.
    /// </summary>
    public static bool Run(string title, string? message, DialogKind kind, UIElement? body, string okText, string? cancelText,
        Func<bool>? validate = null, IInputElement? focus = null)
    {
        var app = Application.Current;
        Brush Res(string key) => (Brush)app.FindResource(key);
        var (accent, soft, icon) = Look(kind);

        var iconBadge = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(19), Background = Brush(soft), VerticalAlignment = VerticalAlignment.Top,
            Child = new Path
            {
                Data = Geometry.Parse(icon), Stroke = Brush(accent), StrokeThickness = 2.2, Width = 18, Height = 18, Stretch = Stretch.Uniform,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            },
        };

        var text = new StackPanel { Margin = new Thickness(14, 1, 0, 0) };
        text.Children.Add(new TextBlock { Text = title, FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = Res("TextBrush"), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(message))
            text.Children.Add(new TextBlock
            {
                Text = message, FontSize = 12.5, Foreground = Res("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0), LineHeight = 18,
            });
        if (body is not null)
        {
            if (body is FrameworkElement fe) fe.Margin = new Thickness(0, 12, 0, 0);
            text.Children.Add(body);
        }

        var head = new DockPanel();
        DockPanel.SetDock(iconBadge, Dock.Left);
        head.Children.Add(iconBadge);
        head.Children.Add(text);

        var ok = new Button
        {
            Content = okText, IsDefault = true, MinWidth = 92, Margin = new Thickness(8, 0, 0, 0),
            Style = (Style)app.FindResource(kind == DialogKind.Danger ? "DangerSolidButton" : "PrimaryButton"),
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button? cancel = null;
        if (cancelText is not null)
        {
            cancel = new Button { Content = cancelText, IsCancel = true, MinWidth = 84, Style = (Style)app.FindResource("SecondaryButton") };
            buttons.Children.Add(cancel);
        }
        buttons.Children.Add(ok);

        var footer = new Border
        {
            Background = Res("SubtleBrush"), BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
            CornerRadius = new CornerRadius(0, 0, 14, 14), Padding = new Thickness(18, 11, 18, 11), Child = buttons,
        };

        var stack = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        stack.Children.Add(footer);
        stack.Children.Add(new Border { Padding = new Thickness(20, 18, 22, 18), Child = head });

        var card = new Border
        {
            Background = Res("PanelBrush"), BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Margin = new Thickness(24), Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 8, Direction = 270, Opacity = 0.22, Color = Color.FromRgb(0x0B, 0x1F, 0x45) },
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(0.96, 0.96), Opacity = 0,
        };

        var owner = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? app.MainWindow;
        if (owner is { IsVisible: false }) owner = null;
        var window = new Window
        {
            Title = title, Content = card, Width = body is null ? 470 : 500, SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = owner is null, Owner = owner, Topmost = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            FontFamily = (FontFamily)app.FindResource("UiFont"),
        };
        window.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { window.DragMove(); } catch (InvalidOperationException) { } };

        ok.Click += (_, _) =>
        {
            if (validate is not null && !validate()) return;
            window.DialogResult = true;
        };
        window.Loaded += (_, _) =>
        {
            var fast = SystemParameters.ClientAreaAnimation;
            var d = TimeSpan.FromMilliseconds(fast ? 170 : 0);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, d) { EasingFunction = ease });
            var s = (ScaleTransform)card.RenderTransform;
            s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, d) { EasingFunction = ease });
            s.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, d) { EasingFunction = ease });
            if (focus is not null) Keyboard.Focus(focus);
            else (cancel ?? ok).Focus();
        };

        var dim = owner?.FindName("DimLayer") as UIElement;
        if (dim is not null) dim.Visibility = Visibility.Visible;
        try
        {
            return window.ShowDialog() == true;
        }
        finally
        {
            if (dim is not null) dim.Visibility = Visibility.Collapsed;
        }
    }

    private static (string Accent, string Soft, string Icon) Look(DialogKind kind) => kind switch
    {
        DialogKind.Success => ("#17A35A", "#E6F6EC", "M5,12 L10,17 L19,7"),
        DialogKind.Warning => ("#E08600", "#FFF3DE", "M12,3 L22,20 H2 Z M12,10 V14 M12,17 V17.1"),
        DialogKind.Danger => ("#DC3B3B", "#FDE9E9", "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,8 V13 M12,16 V16.1"),
        DialogKind.Question => ("#1D6FE8", "#E7F0FD", "M9,9 A3,3 0 1 1 13,11.8 C12.3,12.2 12,12.7 12,13.5 M12,17 V17.1"),
        _ => ("#1D6FE8", "#E7F0FD", "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,11 V16 M12,8 V8.1"),
    };

    private static SolidColorBrush Brush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}
