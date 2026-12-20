using System.Text.RegularExpressions;
using Netrix.Core.Brands;

namespace Netrix.Devices.Cameras;

public sealed record FirmwareCheckResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool CanProceed => Errors.Count == 0;
}

/// <summary>
/// Checks a firmware file against the connected device before anything is sent. Errors block the
/// upgrade; warnings must be read and accepted. The device does its own check too, but a wrong file
/// caught here costs nothing.
/// </summary>
public static partial class FirmwareCheck
{
    public static FirmwareCheckResult Check(string fileName, long length, CameraInfo device, CameraFeatures features)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var name = Path.GetFileName(fileName);
        var ext = Path.GetExtension(name).ToLowerInvariant();

        if (!features.HasFlag(CameraFeatures.FirmwareUpgrade))
            errors.Add("Firmware upgrade isn't available for this device over this protocol.");
        if (length < 512 * 1024)
            errors.Add("The file is too small to be firmware (under 512 KB).");
        if (length > 1024L * 1024 * 1024)
            errors.Add("The file is too large to be camera or NVR firmware (over 1 GB).");
        if (ext is ".zip" or ".rar" or ".7z")
            errors.Add("This is an archive. Unzip it first and choose the firmware file inside.");
        if (ext is ".pdf" or ".txt" or ".doc" or ".docx" or ".exe" or ".jpg" or ".png")
            errors.Add($"A {ext} file isn't firmware.");

        switch (device.Family)
        {
            case BrandFamily.Hikvision when ext != ".dav":
                warnings.Add("Hikvision / Prama firmware is normally a .dav file (digicap.dav). This file isn't.");
                break;
            case BrandFamily.Dahua when ext != ".bin":
                warnings.Add("Dahua / CP Plus firmware is normally a .bin file. This file isn't.");
                break;
        }

        // Firmware names usually carry the model or its platform, e.g. "IPC_G5_EN_STD_5.7.3_220112" or
        // "DH_IPC-HX2XXX-Nova_..._V2.800". A missing match isn't proof of a wrong file (Hikvision often ships
        // a bare digicap.dav), so it's a warning only.
        var tokens = ModelTokens(device.Model);
        var generic = name.StartsWith("digicap", StringComparison.OrdinalIgnoreCase);
        if (!generic && tokens.Count > 0 && !tokens.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"The file name doesn't mention {device.Model}. Make sure it's the firmware for this exact model and region.");
        if (generic)
            warnings.Add("digicap.dav doesn't say which model it's for. Check it came from the download page for this exact model.");

        warnings.Add("Don't unplug the device or close Netrix during the upgrade. Power loss can leave it unusable.");
        return new FirmwareCheckResult(errors, warnings);
    }

    /// <summary>Distinctive parts of a model name: "DS-2CD2143G2-I" → ["2CD2143G2", "2CD2143", "2CD21"].</summary>
    internal static IReadOnlyList<string> ModelTokens(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return [];
        var tokens = new List<string>();
        foreach (Match m in TokenRegex().Matches(model.ToUpperInvariant()))
        {
            var t = m.Value;
            if (t is "DS" or "DH" or "CP" or "IPC" or "HFW" or "HDW" or "NVR" or "DVR" or "XVR" or "UNC" or "UNR" or "UVR" or "PT" || t.Length < 4)
                continue;
            tokens.Add(t);
            var digits = DigitsPrefixRegex().Match(t);
            if (digits.Success && digits.Value.Length >= 4 && digits.Value != t) tokens.Add(digits.Value);
            if (t.Length > 5) tokens.Add(t[..5]);
        }
        return tokens.Distinct().ToList();
    }

    [GeneratedRegex("[A-Z0-9]+")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^\d*[A-Z]*\d+")]
    private static partial Regex DigitsPrefixRegex();
}
