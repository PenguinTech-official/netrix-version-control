using System.Windows.Media;

namespace Netrix.App.ViewModels;

public sealed class NavItem(string group, string label, string iconPath, PageViewModel page, string? badge = null)
{
    public string Group { get; } = group;
    public string Label { get; } = label;
    public Geometry Icon { get; } = Geometry.Parse(iconPath);
    public PageViewModel Page { get; } = page;
    public string? Badge { get; } = badge;
}
