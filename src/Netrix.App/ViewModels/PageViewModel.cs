using CommunityToolkit.Mvvm.ComponentModel;

namespace Netrix.App.ViewModels;

/// <summary>
/// A page shown in the main content area. Until a module is built it shows
/// what is planned for it and in which phase.
/// </summary>
public partial class PageViewModel(string title, string subtitle, string phase, IReadOnlyList<string> planned)
    : ObservableObject
{
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    public string Phase { get; } = phase;
    public IReadOnlyList<string> Planned { get; } = planned;
}
