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
    }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static bool IsVideoDevice(DeviceKind kind, BrandFamily family) =>
        kind is DeviceKind.IpCamera or DeviceKind.Nvr or DeviceKind.Dvr
        || (kind == DeviceKind.Unknown && family is BrandFamily.Hikvision or BrandFamily.Dahua or BrandFamily.TpLink or BrandFamily.Onvif);

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>A saved password to log in with, or "type it" (Credential null).</summary>
public sealed record CredentialChoice(Credential? Credential, string Label)
{
    public override string ToString() => Label;
}
