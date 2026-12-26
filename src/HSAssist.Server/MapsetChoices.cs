using System.Text.Json;
using HSAssist.Core.IO;
using HSAssist.Osu;
using static HSAssist.Server.OsuEndpoints;

namespace HSAssist.Server;

/// <summary>
/// What a project has chosen for each mapset it exports to: the ticks, and how the hitsounds go into its maps. How the project
/// sounds (sample sets, lengths, levels, the hitnormal, the files' format) is the same for all of them. The export settings have
/// the choices for the mapset that is picked, as in every version; this file has those for all, so that they come back with
/// their mapset. Up to 0.2.2 the app does not know it: what such a version left in the settings counts before what is here.
/// </summary>
public static class MapsetChoices
{
    /// <summary>Its place in the project's folder.</summary>
    internal static readonly string FileName = Path.Combine("osu", "mapsets.json");
    private static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, FileName);

    /// <summary>The settings that belong to one mapset (<see cref="OsuSettings"/> says what each is).</summary>
    public sealed record Choice
    {
        public List<string> Difficulties { get; init; } = [];
        public string? BaseDifficulty { get; init; }
        public bool PreviewDifficulty { get; init; }
        public CopyMode Mode { get; init; }
        public bool HitsOnNoObject { get; init; }
        public bool MuteSliderEnds { get; init; }
        public bool MuteSliderSlides { get; init; }

        internal static Choice Of(OsuSettings s) => new()
        {
            Difficulties = s.Difficulties, BaseDifficulty = s.BaseDifficulty, PreviewDifficulty = s.PreviewDifficulty,
            Mode = s.Mode, HitsOnNoObject = s.HitsOnNoObject, MuteSliderEnds = s.MuteSliderEnds, MuteSliderSlides = s.MuteSliderSlides,
        };

        internal OsuSettings In(OsuSettings s) => s with
        {
            Difficulties = Difficulties, BaseDifficulty = BaseDifficulty, PreviewDifficulty = PreviewDifficulty,
            Mode = Mode, HitsOnNoObject = HitsOnNoObject, MuteSliderEnds = MuteSliderEnds, MuteSliderSlides = MuteSliderSlides,
        };

        internal bool Same(Choice other) => this with { Difficulties = other.Difficulties } == other && Difficulties.SequenceEqual(other.Difficulties, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The choices in a file, by the mapsets' folders; null without one. A damaged file throws a <see cref="JsonException"/>.</summary>
    internal static Dictionary<string, Choice>? Parse(string path) =>
        DamagedFile.Parse<Dictionary<string, Choice>>(path, OsuEndpoints.Json) is { } read
            ? new(read.Where(x => x is { Key.Length: > 0, Value.Difficulties: not null }).DistinctBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => KeyValuePair.Create(x.Key, x.Value with { Difficulties = [.. x.Value.Difficulties.Where(MapsetName.IsPlain)], BaseDifficulty = MapsetName.IsPlain(x.Value.BaseDifficulty) ? x.Value.BaseDifficulty : null })),
                StringComparer.OrdinalIgnoreCase) : null;

    private static Dictionary<string, Choice> Read(ProjectSession p) => DamagedFile.Read(PathOf(p), Parse) ?? new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keeps what the settings have for their mapset.</summary>
    internal static void Keep(ProjectSession p, OsuSettings settings)
    {
        if (settings.MapsetFolder is not { Length: > 0 } mapset) return;
        var all = Read(p);
        var (folder, now) = (PerMapset.FolderOf(mapset, p.OutDir), Choice.Of(settings));
        if (all.TryGetValue(folder, out var was) && was.Same(now)) return;
        all[folder] = now;
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(p))!);
        AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(all, OsuEndpoints.Json));
    }

    /// <summary>
    /// The settings with another mapset picked: what was chosen for it before comes back. One picked for the first time has no
    /// ticks, not even the preview's, and its maps are treated like the last one's.
    /// </summary>
    public static OsuSettings Pick(ProjectSession p, OsuSettings settings, string mapset)
    {
        // A version before this one may have saved the settings last.
        Keep(p, settings);
        var next = settings with { MapsetFolder = mapset };
        return Read(p).TryGetValue(PerMapset.FolderOf(mapset, p.OutDir), out var before) ? before.In(next)
            : next with { Difficulties = [], BaseDifficulty = null, PreviewDifficulty = false };
    }

    /// <summary>A mapset of this project's: one with ticks, or one it was written to.</summary>
    /// <param name="Ticked">Its ticked difficulties' names, and the preview's.</param>
    /// <param name="Written">When it was last written to (null: never, or that was undone).</param>
    public sealed record Used(string Folder, IReadOnlyList<string> Ticked, DateTime? Written);

    /// <summary>The mapsets of this project that are there, the picked one included, by name.</summary>
    public static List<Used> Of(ProjectSession p)
    {
        var written = MapsetApply.Backups(WorkFolder(p)).Where(b => b.Manifest is { Complete: true, Restored: false })
            .GroupBy(b => PerMapset.FolderOf(b.Manifest.MapsetFolder, p.OutDir), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(b => b.Manifest.Time), StringComparer.OrdinalIgnoreCase);
        var settings = SettingsOf(p);
        var choices = Read(p);
        if (settings.MapsetFolder is { Length: > 0 } picked) choices[PerMapset.FolderOf(picked, p.OutDir)] = Choice.Of(settings);
        return [.. choices.Keys.Union(written.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(folder => new Used(folder, Names(choices.GetValueOrDefault(folder)), written.TryGetValue(folder, out var time) ? time : null))
            .Where(m => (m.Ticked.Count > 0 || m.Written is not null) && PathRule.Allows(m.Folder, p.OutDir) && Directory.Exists(m.Folder))
            .OrderBy(m => Path.GetFileName(m.Folder), StringComparer.OrdinalIgnoreCase)];
    }

    private static IReadOnlyList<string> Names(Choice? choice) => choice is null ? []
        : [.. choice.Difficulties.Select(OsuFiles.VersionOf), .. choice.PreviewDifficulty ? (IEnumerable<string>)[PreviewExport.DefaultDifficultyName] : []];
}
