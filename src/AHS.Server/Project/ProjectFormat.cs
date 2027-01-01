using System.Text.Json;
using AHS.Core.Refinement;

namespace AHS.Server;

/// <summary>
/// The version of a project's files. refine.json carries <c>formatVersion</c>; a project from before it
/// existed reads as 0. Opening a project older than <see cref="Current"/> first copies its JSON files to a
/// backups folder, then runs the migrations in order (each one in <see cref="ProjectSession"/>), and a
/// project saved by a newer AHS is refused rather than half-read and overwritten. A project only has the version its
/// contents have needed: one that never had what came with <see cref="Newest"/> still opens in the versions before.
/// <list type="bullet">
/// <item>1: every hit is a placed hit (the one-time upgrade of projects that still showed transcribed hits).</item>
/// <item>2: a hit plays exactly where it is kept (before, it was pulled onto the grid as it played: <see cref="PlayedTimes"/>).</item>
/// <item>3: the volume boxes say what osu! plays (before, playback and the export went by a curve osu! does not have: <see cref="PlayedVolumes"/>).</item>
/// <item>4: a device chain has one of the built-in effects (<see cref="AHS.Core.Effects.BuiltInEffect"/>), which 0.2.2 and earlier do not know.</item>
/// <item>5: the song starts where osu! starts it, and that is elsewhere than 0.2.3 and earlier have it (<see cref="RefineFile.StartsAsOsu"/>).</item>
/// </list>
/// </summary>
public static class ProjectFormat
{
    /// <summary>The version every project is brought up to.</summary>
    public const int Current = 3;
    /// <summary>The version of a project with built-in effects in it.</summary>
    public const int WithEffects = 4;
    /// <summary>The version of a project whose song starts elsewhere than it did in earlier versions.</summary>
    public const int WithOsuStart = 5;
    /// <summary>The newest version this build reads.</summary>
    public const int Newest = WithOsuStart;

    public const string BackupsFolder = AHS.Core.Platform.AppPaths.BackupsFolder;

    /// <summary>The project was saved by a newer AHS.</summary>
    public sealed class NewerFormatException(int found) : InvalidOperationException(
        "Saved by a newer AHS. Update AHS to open it.")
    {
        public int Found { get; } = found;
    }

    public static void RequireReadable(RefineFile refine)
    {
        if (refine.FormatVersion > Newest) throw new NewerFormatException(refine.FormatVersion);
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
        ChainEndpoints.Written(projectFolder);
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
        if (files.Count > 0) files.AddRange(new[] { OsuEndpoints.SettingsName, MapsetChoices.FileName }.Select(name => Path.Combine(projectFolder, name)).Where(File.Exists));
        return files;
    }

    /// <summary>A project's files besides refine.json: what each one holds, as a message says it, and its reader (which throws when it is damaged).</summary>
    private static readonly (string File, string Holds, Action<string> Read)[] Parts =
    [
        (AHS.Plugins.ChainFile.DefaultName, "plug-ins", path => ChainSaves.Open(path)),
        (MidiTracks.FileName, "MIDI tracks", path => MidiTracks.Parse(path)),
        (AHS.Core.Automation.AutomationFile.DefaultName, "automation", path => AHS.Core.Automation.AutomationFile.Parse(path)),
        (TrackGroups.FileName, "groups", path => TrackGroups.Parse(path)),
        (TrackOrder.FileName, "track order", path => TrackOrder.Parse(path)),
        (ClipEndpoints.FileName, "sample start, end and gain", path => ClipEndpoints.Parse(path)),
        (ProjectSession.TimingName, "timing", path => ProjectSession.ParseTiming(path)),
        (OsuEndpoints.SettingsName, "export settings", path => OsuEndpoints.Parse(path)),
        (MapsetChoices.FileName, "other mapsets' ticks", path => MapsetChoices.Parse(path)),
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
            catch (JsonException) { damaged.Add(new(name, holds, AHS.Core.IO.DamagedFile.Keep(path))); }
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
    /// The sample files a project refers to that are not on this computer. It still opens (those lanes are silent); this is the line to
    /// tell the user, null when they are all there.
    /// </summary>
    public static string? MissingSamples(string projectFolder, RefineFile refine)
    {
        var samples = refine.LaneSamples.Values.SelectMany(v => v).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var missingSamples = samples.Where(s => !(AHS.Core.IO.PathRule.Allows(s, projectFolder) && File.Exists(s))).ToList();
        return missingSamples.Count == 0 ? null
            : missingSamples.Count == 1 ? $"A sample is missing: {missingSamples[0]}. Its lane is silent until you pick another."
            : $"{missingSamples.Count} of {samples.Count} samples are missing (first: {missingSamples[0]}). Their lanes are silent until you pick others.";
    }

    /// <summary>The same for its plug-ins, whose devices are skipped.</summary>
    public static string? MissingPlugins(IReadOnlyList<AHS.Plugins.ChainDevice> missing)
    {
        var names = missing.Select(d => d.Name).Distinct().ToList();
        return names.Count == 0 ? null : $"Not installed: {string.Join(", ", names)}. {(names.Count == 1 ? "Its" : "Their")} devices are skipped.";
    }
}

/// <summary>A file of a project that cannot be read any more.</summary>
/// <param name="File">Its name in the project's folder.</param>
/// <param name="Holds">What is in it ("plug-ins").</param>
/// <param name="Copy">The copy kept of it; null when none could be made.</param>
public sealed record DamagedPart(string File, string Holds, string? Copy);
