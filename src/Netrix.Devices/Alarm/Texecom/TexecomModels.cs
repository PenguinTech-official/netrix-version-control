namespace Netrix.Devices.Alarm.Texecom;

public enum ZoneCondition { Secure, Active, Tamper, Short }

/// <summary>One zone's live state byte: condition in bits 0-1, flags above.</summary>
public readonly record struct ZoneState(byte Raw)
{
    public ZoneCondition Condition => (ZoneCondition)(Raw & 0x03);
    public bool Fault => (Raw & 0x04) != 0;
    public bool FailedTest => (Raw & 0x08) != 0;
    public bool Alarmed => (Raw & 0x10) != 0;
    public bool ManualBypass => (Raw & 0x20) != 0;
    public bool AutoBypass => (Raw & 0x40) != 0;
    public bool Masked => (Raw & 0x80) != 0;
    public bool Bypassed => ManualBypass || AutoBypass;

    public string Text
    {
        get
        {
            var parts = new List<string> { Condition switch
            {
                ZoneCondition.Active => "Active",
                ZoneCondition.Tamper => "Tamper",
                ZoneCondition.Short => "Short",
                _ => "Secure",
            } };
            if (Fault) parts.Add("Fault");
            if (Masked) parts.Add("Masked");
            if (Alarmed) parts.Add("Alarmed");
            if (Bypassed) parts.Add("Omitted");
            if (FailedTest) parts.Add("Failed test");
            return string.Join(" · ", parts);
        }
    }
}

public sealed record ZoneInfo(int Number, int Type, string Name, ulong Areas)
{
    public string TypeText => TexecomCodes.ZoneType(Type);
    public bool InUse => Type != 0;
}

public enum AreaCondition { Unknown, Disarmed, InExit, InEntry, Armed, PartArmed, InAlarm, PartArmed1, PartArmed2, PartArmed3 }

public sealed record AreaInfo(int Number, string Name, int ExitDelay, int Entry1Delay, int Entry2Delay);

/// <summary>Panel model from GET PANEL IDENTIFICATION, with the sizes that follow from its zone count.</summary>
public sealed record PanelIdentity(string Raw, string Model, int Zones, string Firmware)
{
    public int Areas => Zones switch { <= 24 => 2, <= 64 => 4, <= 88 => 8, <= 168 => 16, _ => 64 };
    public int AreaBitmapBytes => Zones switch { <= 88 => 1, <= 168 => 2, _ => 8 };
    public bool WideZoneNumbers => Zones > 255;
    public int LogCapacity => Zones switch { 24 or 48 => 500, 88 => 1000, 168 => 2000, _ => 0 };
    public int LogEntryBytes => Zones switch { 168 => 9, 640 => 10, _ => 8 };

    public static PanelIdentity Parse(string raw)
    {
        var text = raw.Replace('\0', ' ').Trim();
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int[] sizes = [12, 24, 48, 64, 88, 168, 640];
        var zones = tokens.Select(t => int.TryParse(t, out var n) ? n : 0).FirstOrDefault(n => sizes.Contains(n));
        if (zones == 0) zones = tokens.Select(t => int.TryParse(t, out var n) ? n : 0).FirstOrDefault(n => n > 0);
        var firmware = tokens.LastOrDefault(t => t.Length > 1 && (t[0] is 'V' or 'v') && char.IsDigit(t[1])) ?? (tokens.Length >= 4 ? tokens[3] : "");
        var family = text.Contains("Elite", StringComparison.OrdinalIgnoreCase) ? "Premier Elite" : "Premier";
        return new PanelIdentity(text, zones > 0 ? $"{family} {zones}" : text, zones, firmware);
    }
}

public sealed record PanelPower(double SystemVolts, double BatteryVolts, int SystemCurrent, int BatteryCurrent);

public sealed record TexecomLogEntry(int Type, int Group, int Parameter, ulong Areas, DateTime Time, bool Communicated)
{
    public string TypeText => TexecomCodes.LogEvent(Type);
    public string GroupText => TexecomCodes.Group(Group);
}

public sealed record AreaEvent(int Area, AreaCondition State);
