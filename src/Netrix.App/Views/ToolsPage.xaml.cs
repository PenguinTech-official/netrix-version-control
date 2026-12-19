using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace Netrix.App.Views;

public partial class ToolsPage : UserControl
{
    public ToolsPage() => InitializeComponent();
}

/// <summary>Keeps a ListBox scrolled to its newest line (tool output).</summary>
public static class AutoScroll
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(AutoScroll), new PropertyMetadata(false, OnChanged));

    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool value) => o.SetValue(EnabledProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list || e.NewValue is not true) return;
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add && list.Items.Count > 0)
                list.ScrollIntoView(list.Items[^1]);
        };
    }
}
