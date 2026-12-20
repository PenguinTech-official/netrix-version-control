using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.Core.Cctv;

namespace Netrix.App.ViewModels.Cameras;

/// <summary>Storage, bandwidth and PoE sums for quoting and checking a CCTV job.</summary>
public sealed partial class CctvCalculator : ObservableObject
{
    public IReadOnlyList<Resolution> Resolutions => CctvCalc.Resolutions;
    public IReadOnlyList<CodecChoice> Codecs { get; } =
    [
        new(VideoCodec.H264, "H.264"), new(VideoCodec.H265, "H.265"), new(VideoCodec.H265Plus, "H.265+ / Smart codec"),
    ];

    public sealed record CodecChoice(VideoCodec Codec, string Label)
    {
        public override string ToString() => Label;
    }

    public CctvCalculator()
    {
        _resolution = Resolutions[0];
        _codec = Codecs[1];
        UpdateBitrate();
    }

    // ---- Storage / bandwidth -------------------------------------------------------------

    [ObservableProperty] private int _cameras = 8;
    [ObservableProperty] private Resolution _resolution;
    [ObservableProperty] private CodecChoice _codec;
    [ObservableProperty] private int _fps = 15;
    [ObservableProperty] private int _kbps;
    [ObservableProperty] private int _recordPercent = 100;
    [ObservableProperty] private double _days = 30;
    [ObservableProperty] private double _diskTb = 4;
    [ObservableProperty] private double _linkMbps = 100;

    partial void OnResolutionChanged(Resolution value) => UpdateBitrate();
    partial void OnCodecChanged(CodecChoice value) => UpdateBitrate();
    partial void OnFpsChanged(int value) => UpdateBitrate();
    partial void OnCamerasChanged(int value) => Raise();
    partial void OnKbpsChanged(int value) => Raise();
    partial void OnRecordPercentChanged(int value) => Raise();
    partial void OnDaysChanged(double value) => Raise();
    partial void OnDiskTbChanged(double value) => Raise();
    partial void OnLinkMbpsChanged(double value) => Raise();

    private void UpdateBitrate()
    {
        if (Resolution is null || Codec is null) return;
        Kbps = CctvCalc.SuggestKbps(Resolution, Codec.Codec, Fps);
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(StorageText));
        OnPropertyChanged(nameof(DaysText));
        OnPropertyChanged(nameof(BandwidthText));
        OnPropertyChanged(nameof(LinkWarning));
    }

    private double NeededTb => CctvCalc.StorageTb(Cameras, Kbps, Days, RecordPercent);

    public string StorageText =>
        $"{NeededTb:0.0} TB for {Days:0} days → buy {CctvCalc.SuggestDiskTb(NeededTb):0} TB ({NeededTb / Math.Max(1, Days) * 1000:0} GB a day)";

    public string DaysText => $"{CctvCalc.DaysOnDisk(DiskTb, Cameras, Kbps, RecordPercent):0} days on {DiskTb:0.#} TB";

    public string BandwidthText
    {
        get
        {
            var total = CctvCalc.TotalMbps(Cameras, Kbps);
            return $"{total:0.0} Mbps recording · {CctvCalc.LinkUsePercent(total, LinkMbps):0}% of a {LinkMbps:0} Mbps link";
        }
    }

    public string? LinkWarning => CctvCalc.LinkUsePercent(CctvCalc.TotalMbps(Cameras, Kbps), LinkMbps) switch
    {
        > 90 => "Too much for this link: frames will drop. Use a faster uplink or split the cameras.",
        > 70 => "Close to the limit: leave headroom for remote viewing.",
        _ => null,
    };

    // ---- PoE -----------------------------------------------------------------------------

    [ObservableProperty] private int _poeCameras = 8;
    [ObservableProperty] private double _poeCameraWatts = 6;
    [ObservableProperty] private int _poePtz;
    [ObservableProperty] private double _poePtzWatts = 25;
    [ObservableProperty] private int _poeOther;
    [ObservableProperty] private double _poeOtherWatts = 7;
    [ObservableProperty] private double _poeBudget = 120;

    partial void OnPoeCamerasChanged(int value) => RaisePoe();
    partial void OnPoeCameraWattsChanged(double value) => RaisePoe();
    partial void OnPoePtzChanged(int value) => RaisePoe();
    partial void OnPoePtzWattsChanged(double value) => RaisePoe();
    partial void OnPoeOtherChanged(int value) => RaisePoe();
    partial void OnPoeOtherWattsChanged(double value) => RaisePoe();
    partial void OnPoeBudgetChanged(double value) => RaisePoe();

    private void RaisePoe()
    {
        OnPropertyChanged(nameof(PoeText));
        OnPropertyChanged(nameof(PoeWarning));
    }

    private (double Watts, double Percent) Poe =>
        CctvCalc.PoeUse([(PoeCameras, PoeCameraWatts), (PoePtz, PoePtzWatts), (PoeOther, PoeOtherWatts)], PoeBudget);

    public string PoeText => $"{Poe.Watts:0} W of {PoeBudget:0} W ({Poe.Percent:0}%)";

    public string? PoeWarning => Poe.Percent switch
    {
        > 100 => "Over budget: some ports won't power up. Use a bigger switch or a PoE injector for the PTZ.",
        > 80 => "Over 80%: IR at night and heaters in winter draw more. Leave some headroom.",
        _ => $"Runs over {CctvCalc.PoeMaxMetres} m need a PoE extender.",
    };
}
