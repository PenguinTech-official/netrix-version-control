using System.Windows;

namespace Netrix.App.Themes;

/// <summary>
/// Light (default) or dark colours. All colours live in Colors.Light.xaml / Colors.Dark.xaml (same
/// keys); the styles in Light.xaml look them up when first used, so swapping the colour dictionary
/// before the first window is built recolours everything. Changing it takes a restart.
/// </summary>
public static class Theme
{
    /// <summary>Swaps in the dark colours when <paramref name="dark"/>; call before any window is created.</summary>
    public static void Apply(ResourceDictionary resources, bool dark)
    {
        if (!dark) return;
        var dictionaries = resources.MergedDictionaries;
        var index = dictionaries.ToList().FindIndex(d => d.Source?.OriginalString.EndsWith("Colors.Light.xaml", StringComparison.OrdinalIgnoreCase) == true);
        var darkColors = new ResourceDictionary { Source = new Uri("pack://application:,,,/Netrix;component/Themes/Colors.Dark.xaml") };
        if (index >= 0) dictionaries[index] = darkColors;
        else dictionaries.Insert(0, darkColors);
    }
}
