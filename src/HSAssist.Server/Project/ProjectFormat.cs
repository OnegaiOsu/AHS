using System.Text.Json;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>
/// The version of a project's files. refine.json carries <c>formatVersion</c>; a project from before it
/// existed reads as 0. Opening a project older than <see cref="Current"/> first copies its JSON files to a
/// backups folder, then runs the migrations in order (each one in <see cref="ProjectSession"/>), and a
/// project saved by a newer HSAssist is refused rather than half-read and overwritten.
/// <list type="bullet">
/// <item>1: every hit is a placed hit (the one-time upgrade of projects that still showed transcribed hits).</item>
/// <item>2: a hit plays exactly where it is kept (before, it was pulled onto the grid as it played: <see cref="PlayedTimes"/>).</item>
/// <item>3: the volume boxes say what osu! plays (before, playback and the export went by a curve osu! does not have: <see cref="PlayedVolumes"/>).</item>
/// </list>
/// </summary>
public static class ProjectFormat
{
    /// <summary>The version this build reads and writes.</summary>
    public const int Current = 3;

    public const string BackupsFolder = "backups";

    /// <summary>The project was saved by a newer HSAssist.</summary>
    public sealed class NewerFormatException(int found) : InvalidOperationException(
        $"This project was saved by a newer AHS (project format {found}; this version reads up to {Current}). Update AHS to open it.")
    {
        public int Found { get; } = found;
    }

    public static void RequireReadable(RefineFile refine)
    {
        if (refine.FormatVersion > Current) throw new NewerFormatException(refine.FormatVersion);
    }

    /// <summary>Before a project opens: refuses a newer one, and backs an older one up (its migrations rewrite its files).</summary>
    public static string? Prepare(string projectFolder, RefineFile refine)
    {
        RequireReadable(refine);
        return refine.FormatVersion < Current ? Backup(projectFolder, refine.FormatVersion) : null;
    }

    /// <summary>
    /// Copies the project's JSON files into backups\v&lt;from&gt;-&lt;time&gt; (a few megabytes: the song and stems are not copied)
    /// before a migration rewrites them. Returns the folder, or null when there was nothing to copy.
    /// </summary>
    public static string? Backup(string projectFolder, int from, DateTime? now = null) => Backup(projectFolder, $"v{from}-{(now ?? DateTime.Now):yyyyMMdd-HHmmss}");

    /// <summary>The same into backups\&lt;name&gt; (or name-2, ... when that is taken).</summary>
    public static string? Backup(string projectFolder, string name)
    {
        var files = BackedUp(projectFolder);
        if (files.Count == 0) return null;
        string folder = Path.Combine(projectFolder, BackupsFolder, name);
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(projectFolder, BackupsFolder, $"{name}-{n}");
        Directory.CreateDirectory(folder);
        foreach (string file in files)
        {
            string copy = Path.Combine(folder, Path.GetRelativePath(projectFolder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        return folder;
    }

    /// <summary>The files a backup holds: the project's own JSON files, and its export settings.</summary>
    public static List<string> BackedUp(string projectFolder)
    {
        var files = Directory.EnumerateFiles(projectFolder, "*.json").ToList();
        string export = Path.Combine(projectFolder, "osu", "settings.json");
        if (files.Count > 0 && File.Exists(export)) files.Add(export);
        return files;
    }

    /// <summary>A project's files besides refine.json: what each one holds, as a message says it, and its reader (which throws when it is damaged).</summary>
    private static readonly (string File, string Holds, Action<string> Read)[] Parts =
    [
        (HSAssist.Plugins.ChainFile.DefaultName, "plug-ins", path => HSAssist.Plugins.ChainFile.Load(path)),
        (MidiTracks.FileName, "MIDI tracks", path => MidiTracks.Parse(path)),
        (HSAssist.Core.Automation.AutomationFile.DefaultName, "automation", path => HSAssist.Core.Automation.AutomationFile.Parse(path)),
        (TrackGroups.FileName, "groups", path => TrackGroups.Parse(path)),
        (TrackOrder.FileName, "track order", path => TrackOrder.Parse(path)),
        (ClipEndpoints.FileName, "sample start, end and gain", path => ClipEndpoints.Parse(path)),
        (ProjectSession.TimingName, "timing", path => ProjectSession.ParseTiming(path)),
        (OsuEndpoints.SettingsName, "export settings", path => OsuEndpoints.Parse(path)),
    ];

    /// <summary>
    /// The project's files that are damaged. It opens as if they were not there, and a copy of each is kept beside it now, before
    /// anything is written.
    /// </summary>
    public static List<DamagedPart> DamagedParts(string projectFolder)
    {
        var damaged = new List<DamagedPart>();
        foreach (var (name, holds, read) in Parts)
        {
            string path = Path.Combine(projectFolder, name);
            try { read(path); }
            catch (JsonException) { damaged.Add(new(name, holds, HSAssist.Core.IO.DamagedFile.Keep(path))); }
        }
        return damaged;
    }

    /// <summary>The message about damaged files: what the project opened without, and where they are now.</summary>
    public static (string Title, string Text) About(IReadOnlyList<DamagedPart> damaged)
    {
        static string Listed(IEnumerable<string> all) => all.ToList() is { Count: > 1 } list ? $"{string.Join(", ", list[..^1])} and {list[^1]}" : all.First();
        string text = $"It opened without its {Listed(damaged.Select(d => d.Holds))}.";
        var kept = damaged.Where(d => d.Copy is not null).Select(d => Path.Combine(Path.GetDirectoryName(d.File)!, Path.GetFileName(d.Copy)!)).ToList();
        var not = damaged.Where(d => d.Copy is null).Select(d => d.File).ToList();
        if (kept.Count > 0) text += $" The damaged file{(kept.Count == 1 ? " is" : "s are")} kept in its folder as {Listed(kept)}.";
        if (not.Count > 0) text += $" {Listed(not)} could not be copied: copy {(not.Count == 1 ? "it" : "them")} yourself before you change anything.";
        return ("Part of this project is damaged", text);
    }

    /// <summary>
    /// What a project refers to that is not on this computer: its sample files and its VST3 plug-ins.
    /// The project still opens (those lanes are silent, those devices skipped); these are the lines to tell the user.
    /// </summary>
    public static List<string> MissingThings(string projectFolder, RefineFile refine)
    {
        var notes = new List<string>();
        var samples = refine.LaneSamples.Values.SelectMany(v => v).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var missingSamples = samples.Where(s => !File.Exists(s)).ToList();
        if (missingSamples.Count > 0)
            notes.Add($"{missingSamples.Count} of this project's {samples.Count} sample file(s) are not on this computer (first: {missingSamples[0]}). Those lanes stay silent until you pick other samples.");
        var plugins = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        string chains = Path.Combine(projectFolder, "chains.json");
        if (File.Exists(chains))
        {
            try { using var file = File.OpenRead(chains); using var doc = JsonDocument.Parse(file); CollectPlugins(doc.RootElement, plugins); }
            catch (JsonException) { /* see DamagedParts */ }
        }
        var missingPlugins = plugins.Where(p => !File.Exists(p) && !Directory.Exists(p)).ToList();
        if (missingPlugins.Count > 0)
            notes.Add($"{missingPlugins.Count} plug-in(s) this project uses are not installed: {string.Join(", ", missingPlugins.Select(Path.GetFileNameWithoutExtension))}. Their devices are skipped (an instrument track stays silent) until they are installed.");
        return notes;
    }

    private static void CollectPlugins(JsonElement e, SortedSet<string> into)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in e.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && property.Name.Equals("path", StringComparison.OrdinalIgnoreCase)
                        && property.Value.GetString() is { } path && path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
                        into.Add(path);
                    else CollectPlugins(property.Value, into);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) CollectPlugins(item, into);
                break;
        }
    }
}

/// <summary>A file of a project that cannot be read any more.</summary>
/// <param name="File">Its name in the project's folder.</param>
/// <param name="Holds">What is in it ("plug-ins").</param>
/// <param name="Copy">The copy kept of it; null when none could be made.</param>
public sealed record DamagedPart(string File, string Holds, string? Copy);
