using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using Netrix.Core;

namespace Netrix.App.Services;

public enum ActivityKind { Success, Info, Warning, Danger }

public sealed record ActivityEntry(DateTime At, ActivityKind Kind, string Text);

/// <summary>Short history of what happened (scans, devices found, monitor alerts) for the dashboard. Keeps the last 100 entries on disk.</summary>
public sealed class ActivityLog
{
    private const int Max = 100;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly string _path;

    public ActivityLog() : this(Path.Combine(AppPaths.DataDirectory, "activity.json")) { }

    public ActivityLog(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<List<ActivityEntry>>(File.ReadAllText(_path)) is { } saved)
                foreach (var e in saved.Take(Max)) Entries.Add(e);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { }
    }

    /// <summary>Newest first.</summary>
    public ObservableCollection<ActivityEntry> Entries { get; } = [];

    public void Add(ActivityKind kind, string text) => AddRange([(kind, text)]);

    /// <summary>Adds several entries (oldest first) and writes the file once.</summary>
    public void AddRange(IReadOnlyCollection<(ActivityKind Kind, string Text)> entries)
    {
        if (entries.Count == 0) return;
        foreach (var (kind, text) in entries) Entries.Insert(0, new ActivityEntry(DateTime.Now, kind, text));
        while (Entries.Count > Max) Entries.RemoveAt(Entries.Count - 1);
        SafeFile.TryWrite(_path, JsonSerializer.Serialize(Entries, Json));
    }

    /// <summary>"just now", "5 min ago", "3 h ago", "yesterday", "12 Dec".</summary>
    public static string Ago(DateTime at, DateTime now)
    {
        var d = now - at;
        if (d.TotalSeconds < 45) return "just now";
        if (d.TotalMinutes < 60) return $"{Math.Max(1, (int)d.TotalMinutes)} min ago";
        if (d.TotalHours < 24 && at.Date == now.Date) return $"{(int)d.TotalHours} h ago";
        if (at.Date == now.Date.AddDays(-1)) return "yesterday";
        return at.ToString("d MMM");
    }
}
