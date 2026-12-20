using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Netrix.App.ViewModels;

public sealed partial class NavItem(string group, string label, string iconPath, object page) : ObservableObject
{
    public string Group { get; } = group;
    public string Label { get; } = label;
    public Geometry Icon { get; } = Geometry.Parse(iconPath);
    public object Page { get; } = page;

    /// <summary>Small red count beside the label (e.g. devices offline); null hides it.</summary>
    [ObservableProperty] private string? _badge;
}
