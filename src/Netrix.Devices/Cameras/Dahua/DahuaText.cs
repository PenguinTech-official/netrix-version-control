using System.Globalization;
using System.Text.RegularExpressions;

namespace Netrix.Devices.Cameras.Dahua;

/// <summary>Parses Dahua CGI "key=value" responses, e.g. "table.Network.eth0.IPAddress=192.168.1.108".</summary>
internal sealed class DahuaText
{
    private readonly Dictionary<string, string> _values;

    private DahuaText(Dictionary<string, string> values) => _values = values;

    public static DahuaText Parse(string body)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return new DahuaText(values);
    }

    public int Count => _values.Count;

    public IEnumerable<string> Keys => _values.Keys;

    public string? this[string key] => _values.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

    /// <summary>Value for the first key that exists, trying each name (with and without a "table." prefix).</summary>
    public string? Get(params string[] keys)
    {
        foreach (var k in keys)
        {
            if (this[k] is { } v) return v;
            if (this["table." + k] is { } t) return t;
        }
        return null;
    }

    public int? Int(params string[] keys) =>
        Get(keys) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)Math.Round(d) : null;

    public long? Long(params string[] keys) =>
        Get(keys) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d : null;

    public bool? Bool(params string[] keys) => Get(keys) is { } v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) : null;

    /// <summary>Distinct indexes of an array in the keys, e.g. "ChannelTitle" → 0, 1, 2 from "table.ChannelTitle[2].Name".</summary>
    public IReadOnlyList<int> Indexes(string arrayName)
    {
        var rx = new Regex(@"(?:^|\.)" + Regex.Escape(arrayName) + @"\[(\d+)\]", RegexOptions.IgnoreCase);
        return _values.Keys
            .Select(k => rx.Match(k))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct().Order().ToList();
    }

    /// <summary>Dahua answers "OK" to successful set calls; anything else is an error.</summary>
    public static bool IsOk(string body) => body.Trim().StartsWith("OK", StringComparison.OrdinalIgnoreCase);
}
