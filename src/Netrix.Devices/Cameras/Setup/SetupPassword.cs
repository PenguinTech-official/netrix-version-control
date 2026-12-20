namespace Netrix.Devices.Cameras.Setup;

/// <summary>
/// Password rules that both Hikvision/Prama activation and Dahua/CP Plus initialisation accept:
/// 8–16 characters, at least two of lower case, upper case, digits and symbols, and none of the
/// characters some firmware rejects.
/// </summary>
public static class SetupPassword
{
    public const string Rejected = "'\";:& ";

    /// <summary>Returns why the password won't be accepted, or null when it's fine.</summary>
    public static string? Problem(string? password, string? confirm = null)
    {
        if (string.IsNullOrEmpty(password)) return "Type the admin password the new devices should get.";
        if (password.Length is < 8 or > 16) return "Use 8 to 16 characters (Hikvision allows 16 at most).";
        if (password.Any(c => Rejected.Contains(c) || char.IsControl(c) || c > '~'))
            return "Don't use spaces, quotes, ; : or & — some firmware refuses them.";
        var kinds = new[] { password.Any(char.IsLower), password.Any(char.IsUpper), password.Any(char.IsDigit), password.Any(c => !char.IsLetterOrDigit(c)) }.Count(k => k);
        if (kinds < 2) return "Mix at least two of: lower case, upper case, digits, symbols.";
        if (password.Contains("admin", StringComparison.OrdinalIgnoreCase)) return "The password can't contain \"admin\".";
        if (confirm is not null && confirm != password) return "The two passwords don't match.";
        return null;
    }

    /// <summary>Weak / medium / strong, roughly as the device web pages rate it.</summary>
    public static string Strength(string? password)
    {
        if (string.IsNullOrEmpty(password) || Problem(password) is not null) return "";
        var kinds = new[] { password.Any(char.IsLower), password.Any(char.IsUpper), password.Any(char.IsDigit), password.Any(c => !char.IsLetterOrDigit(c)) }.Count(k => k);
        return kinds >= 3 && password.Length >= 10 ? "Strong" : kinds >= 3 ? "Medium" : "Weak (the device may refuse it)";
    }
}
