using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Netrix.App.Views;

/// <summary>
/// Attached properties used by the theme: an icon on any button, a busy state that swaps the icon
/// for a spinner, and a short fade-and-rise when an element appears.
/// </summary>
public static class Ui
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(Geometry), typeof(Ui), new FrameworkPropertyMetadata(null));

    public static Geometry? GetIcon(DependencyObject o) => (Geometry?)o.GetValue(IconProperty);
    public static void SetIcon(DependencyObject o, Geometry? value) => o.SetValue(IconProperty, value);

    public static readonly DependencyProperty BusyProperty = DependencyProperty.RegisterAttached(
        "Busy", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false));

    public static bool GetBusy(DependencyObject o) => (bool)o.GetValue(BusyProperty);
    public static void SetBusy(DependencyObject o, bool value) => o.SetValue(BusyProperty, value);

    /// <summary>Fades the element in and lifts it a few pixels whenever it is loaded or becomes visible.</summary>
    public static readonly DependencyProperty EnterProperty = DependencyProperty.RegisterAttached(
        "Enter", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnEnterChanged));

    public static bool GetEnter(DependencyObject o) => (bool)o.GetValue(EnterProperty);
    public static void SetEnter(DependencyObject o, bool value) => o.SetValue(EnterProperty, value);

    private static void OnEnterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el || e.NewValue is not true) return;
        el.Loaded += (_, _) => PlayEnter(el);
        el.IsVisibleChanged += (_, args) => { if (args.NewValue is true) PlayEnter(el); };
    }

    public static void PlayEnter(FrameworkElement el)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var shift = el.RenderTransform as TranslateTransform ?? new TranslateTransform();
        el.RenderTransform = shift;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(180);
        el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, time) { EasingFunction = ease });
    }
}

/// <summary>
/// One-way binding from a PasswordBox to a view-model string (typed text → view model).
/// PasswordBox.Password isn't bindable by design; this keeps the text out of the visual tree.
/// </summary>
public static class PasswordBinding
{
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.RegisterAttached(
        "Password", typeof(string), typeof(PasswordBinding),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnChanged));

    public static string GetPassword(DependencyObject d) => (string)d.GetValue(PasswordProperty);
    public static void SetPassword(DependencyObject d, string value) => d.SetValue(PasswordProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.PasswordBox box) return;
        box.PasswordChanged -= OnPasswordChanged;
        if (box.Password != (string?)e.NewValue) box.Password = (string?)e.NewValue ?? "";
        box.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var box = (System.Windows.Controls.PasswordBox)sender;
        SetPassword(box, box.Password);
    }
}
