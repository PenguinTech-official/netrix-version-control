using Microsoft.VisualBasic.FileIO;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Fingerprinting;

/// <summary>
/// MAC prefix → organisation, loaded from the IEEE "oui.csv" registry file the user
/// imports once (IEEE blocks automated downloads, so the file is not shipped).
/// </summary>
public sealed class OuiDatabase
{
    public const string IeeeDownloadPage = "https://standards-oui.ieee.org/oui/oui.csv";

    private readonly Dictionary<string, string> _byPrefix;

    private OuiDatabase(Dictionary<string, string> byPrefix) => _byPrefix = byPrefix;

    public static OuiDatabase Empty { get; } = new(new Dictionary<string, string>());

    public int Count => _byPrefix.Count;

    /// <summary>Organisation for a MAC, or null (also null for randomised/locally administered MACs).</summary>
    public string? Lookup(string? mac)
    {
        if (MacAddressFormat.IsLocallyAdministered(mac)) return null;
        var oui = MacAddressFormat.Oui(mac);
        return oui is not null && _byPrefix.TryGetValue(oui.Replace(":", ""), out var org) ? org : null;
    }

    /// <summary>Loads the IEEE CSV (columns: Registry, Assignment, Organization Name, Organization Address).</summary>
    public static OuiDatabase LoadCsv(TextReader reader)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var parser = new TextFieldParser(reader) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        var header = true;
        while (!parser.EndOfData)
        {
            string[]? fields;
            try { fields = parser.ReadFields(); }
            catch (MalformedLineException) { continue; }
            if (fields is null || fields.Length < 3) continue;
            if (header) { header = false; if (fields[0] == "Registry") continue; }

            var assignment = fields[1].Trim();
            if (assignment.Length == 6) // MA-L (24-bit) prefixes only
                map.TryAdd(assignment, fields[2].Trim());
        }
        return new OuiDatabase(map);
    }

    public static OuiDatabase LoadFile(string path)
    {
        if (!File.Exists(path)) return Empty;
        using var reader = new StreamReader(path);
        return LoadCsv(reader);
    }

    /// <summary>Checks a file really is the IEEE list before it is imported.</summary>
    public static bool LooksLikeIeeeCsv(string path)
    {
        using var reader = new StreamReader(path);
        var first = reader.ReadLine();
        return first is not null && first.StartsWith("Registry,Assignment,Organization Name", StringComparison.Ordinal);
    }
}
