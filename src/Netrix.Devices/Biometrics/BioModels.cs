namespace Netrix.Devices.Biometrics;

/// <summary>ZKTeco privilege levels as stored on the device.</summary>
public enum BioPrivilege
{
    User = 0,
    Enroller = 1,
    Admin = 2,
    SuperAdmin = 3,
}

public sealed record BioFinger(int Finger, int Flag, string Data);

/// <summary>A user on a ZKTeco/eSSL terminal. Templates and face are only filled when asked for.</summary>
public sealed record BioUser
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public BioPrivilege Privilege { get; init; }
    public string Password { get; init; } = "";
    public string Card { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<BioFinger> Fingers { get; init; } = [];
    public string? Face { get; init; }
    public int FaceLength { get; init; }

    public bool IsAdmin => Privilege is BioPrivilege.Admin or BioPrivilege.SuperAdmin;
}

public sealed record BioCounts(
    int? Users, int? Admins, int? Fingerprints, int? Faces, int? Passwords, int? Logs,
    int? UserCapacity, int? FingerprintCapacity, int? FaceCapacity, int? LogCapacity);

public sealed record BioDeviceInfo(
    string? Model, string? ProductCode, string? SerialNumber, string? Firmware, string? Platform, string? MacAddress,
    string? Vendor, string? FingerprintAlgorithm, string? FaceAlgorithm, bool HasFace, BioCounts Counts)
{
    public string Brand => Vendor is { } v && v.Contains("essl", StringComparison.OrdinalIgnoreCase) ? "eSSL" : "ZKTeco";
}

public sealed record AttendanceLog(string UserId, DateTime Time, int VerifyMode, int InOutMode, int WorkCode)
{
    public string VerifyText => VerifyMode switch
    {
        0 => "Password",
        1 => "Fingerprint",
        2 => "Card",
        3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 => "Combined",
        15 => "Face",
        25 => "Palm",
        _ => VerifyMode.ToString(),
    };

    public string InOutText => InOutMode switch
    {
        0 => "Check in",
        1 => "Check out",
        2 => "Break out",
        3 => "Break in",
        4 => "OT in",
        5 => "OT out",
        _ => InOutMode.ToString(),
    };
}

/// <summary>Something that didn't copy for one user (the rest still copied).</summary>
public sealed record BioProblem(string UserId, string What, string Reason);

public static class FingerNames
{
    private static readonly string[] Names =
    [
        "Left little", "Left ring", "Left middle", "Left index", "Left thumb",
        "Right thumb", "Right index", "Right middle", "Right ring", "Right little",
    ];

    public static string Name(int finger) => finger is >= 0 and < 10 ? Names[finger] : $"Finger {finger}";

    public static IReadOnlyList<(int Index, string Name)> All { get; } = Names.Select((n, i) => (i, n)).ToList();
}
