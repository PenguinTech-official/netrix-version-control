using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.Core.Models;
using Netrix.Data;

namespace Netrix.App.Services;

/// <summary>App-wide state shared by the pages: the list of sites and the active one.</summary>
public partial class AppState(SiteRepository sites, SettingsStore settings) : ObservableObject
{
    public ObservableCollection<Site> Sites { get; } = [];

    [ObservableProperty]
    private Site? _activeSite;

    partial void OnActiveSiteChanged(Site? value)
    {
        settings.Current.ActiveSiteId = value?.Id;
        settings.Save();
    }

    public async Task ReloadSitesAsync(Guid? select = null)
    {
        var wanted = select ?? ActiveSite?.Id ?? settings.Current.ActiveSiteId;
        var list = await sites.ListSitesAsync();
        Sites.Clear();
        foreach (var s in list) Sites.Add(s);
        ActiveSite = Sites.FirstOrDefault(s => s.Id == wanted) ?? Sites.FirstOrDefault();
    }
}
