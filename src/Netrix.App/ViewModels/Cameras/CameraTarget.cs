using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.Core.Brands;
using Netrix.Core.Models;

namespace Netrix.App.ViewModels.Cameras;

/// <summary>A camera, NVR or DVR you can connect to: from the active site, the last scan, or typed in.</summary>
public sealed partial class CameraTarget : ObservableObject
{
    public required string Host { get; set; }
    public string? Brand { get; set; }
    public BrandFamily Family { get; set; }
    public DeviceKind Kind { get; set; }
    public string? Model { get; set; }
    public string? Mac { get; set; }
    public string? Name { get; set; }
    public IReadOnlyCollection<int> OpenPorts { get; set; } = [];
    public Guid? CredentialId { get; set; }
    public string Source { get; set; } = "Added";

    /// <summary>Factory-new or reset: Hikvision "not activated" or Dahua/CP Plus "not initialised".</summary>
    public bool NeedsSetup { get; set; }
    public string? Serial { get; set; }

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool? _statusOk;

    public string Title => Name ?? Model ?? Brand ?? "Unknown device";

    public string Subtitle => string.Join(" · ", new[]
    {
        Host,
        Brand,
        Kind == DeviceKind.Unknown ? null : DeviceRow.KindLabel(Kind),
        Source,
        NeedsSetup ? (Family == BrandFamily.Hikvision ? "not activated" : "not initialised") : null,
    }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static bool IsVideoDevice(DeviceKind kind, BrandFamily family) =>
        kind is DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr
        || (kind == DeviceKind.Unknown && family is BrandFamily.Hikvision or BrandFamily.Dahua or BrandFamily.TpLink or BrandFamily.Onvif);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>A saved password to log in with, or "type it" (Credential null).</summary>
public static class CredentialPicker
{
    /// <summary>
    /// The password to offer for <paramref name="host"/>: the one that worked last time, else the saved one
    /// whose IP field covers this host most closely (192.168.1.64 before 192.168.1.200-210 before a /24),
    /// else whatever was chosen before.
    /// </summary>
    public static CredentialChoice? Pick(IEnumerable<CredentialChoice> choices, string host, Guid? lastUsed, CredentialChoice? current)
    {
        var list = choices as IList<CredentialChoice> ?? choices.ToList();
        return list.FirstOrDefault(c => lastUsed is not null && c.Credential?.Id == lastUsed)
            ?? list.Where(c => c.Credential is not null)
                   .Select(c => (Choice: c, Size: Netrix.Core.Networking.IpPattern.Match(c.Credential!.Url, host)))
                   .Where(x => x.Size is not null)
                   .OrderBy(x => x.Size)
                   .Select(x => x.Choice)
                   .FirstOrDefault()
            // Keep the previous choice unless it was saved for other IPs.
            ?? (current?.Credential?.Url is { } url && Netrix.Core.Networking.IpPattern.Ranges(url).Any() ? list.FirstOrDefault() : current)
            ?? list.FirstOrDefault();
    }
}

public sealed record CredentialChoice(Credential? Credential, string Label)
{
    public override string ToString() => Label;
}
