using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;

namespace HSAssist.Core.Refinement;

/// <summary>One section in refine.json: bars (1-based, inclusive), samples per lane, optional fixed thresholds.</summary>
/// <summary>One autofill: the example window, which drum lanes it replaced outside it, and the hits it put there.</summary>
public sealed class AutofillRun
{
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("lanes")] public List<string> Lanes { get; set; } = [];
    [JsonPropertyName("replaces")] public List<DrumLane> Replaces { get; set; } = [];
    [JsonPropertyName("hits")] public List<AutofillHit> Hits { get; set; } = [];
}

public sealed record AutofillHit(
    [property: JsonPropertyName("lane")] DrumLane Lane,
    [property: JsonPropertyName("time")] double Time,
    [property: JsonPropertyName("velocity")] double Velocity,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("flag")] string? Flag,
    [property: JsonPropertyName("instrument")] string? Instrument = null);

/// <summary>
/// One lane of the project: its id (kick, or kick-2 for a second kick lane), its sound type (one of the
/// sample lanes, or perc for any other sound), and optionally its own name and MIDI note.
/// </summary>
public sealed class InstrumentEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("note")] public int? Note { get; set; }
}

public sealed class SectionEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "Section";
    [JsonPropertyName("firstBar")] public int FirstBar { get; set; } = 1;
    [JsonPropertyName("lastBar")] public int LastBar { get; set; } = 1;
    [JsonPropertyName("samples")] public Dictionary<string, List<string>> Samples { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("thresholds")] public Dictionary<string, double> Thresholds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A song's refine.json: its sections, the samples each section's lanes use, and the user's fixes.
/// Written by hand for now; the editor will write the same file. Without "sections", the top-level
/// "samples" apply to the whole song.
/// <code>
/// {
///   "sections": [
///     { "name": "Intro", "firstBar": 1, "lastBar": 16, "samples": { "kick": ["D:\...\kick_a.wav"] } },
///     { "name": "Drop", "firstBar": 17, "lastBar": 48, "samples": { "kick": ["D:\...\kick_b.wav"] },
///       "thresholds": { "kick": 0.35 } }
///   ],
///   "kickPitchBank": [-4, -2, 2, 4],
///   "corrections": { "kick": { "add": [12.34], "reject": [56.78] } }
/// }
/// </code>
/// </summary>
public sealed class RefineFile
{
    public const string DefaultName = "refine.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    [JsonPropertyName("sections")] public List<SectionEntry>? Sections { get; set; }
    [JsonPropertyName("samples")] public Dictionary<string, List<string>>? Samples { get; set; }
    [JsonPropertyName("kickPitchBank")] public List<double>? KickPitchBank { get; set; }
    [JsonPropertyName("corrections")] public SongCorrections Corrections { get; set; } = new();
    /// <summary>Set once the project's hits are all placed hits (projects from before kept detected hits too).</summary>
    [JsonPropertyName("placedOnly")] public bool PlacedOnly { get; set; }
    /// <summary>The song this project belongs to (listed on the open screen): the project's own copy.</summary>
    [JsonPropertyName("songPath")] public string? SongPath { get; set; }
    /// <summary>Where the song was imported from (never moved or changed); its folder is searched for hitsounds.</summary>
    [JsonPropertyName("sourcePath")] public string? SourcePath { get; set; }
    /// <summary>SHA-256 of the song's file, so importing the same song again reuses its separated stems.</summary>
    [JsonPropertyName("audioHash")] public string? AudioHash { get; set; }
    /// <summary>The lanes the user added, in order. Null for projects from before instruments: every lane.</summary>
    [JsonPropertyName("instruments")] public List<string>? Instruments { get; set; }
    /// <summary>The lanes with their types, names and notes (replaces "instruments", which stays readable).</summary>
    [JsonPropertyName("instrumentLanes")] public List<InstrumentEntry>? InstrumentLanes { get; set; }
    /// <summary>The first answer to "auto-detect the whole song?", kept for projects from before it was asked per lane.</summary>
    [JsonPropertyName("autoDetect")] public bool? AutoDetect { get; set; }
    /// <summary>Per lane: use the transcription's hits for the whole song (true), or not (false). Missing: not asked yet.</summary>
    [JsonPropertyName("detect")] public Dictionary<string, bool> Detect { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The closest one-shot picked for each lane, fixed when the lane was added (or Closest was pressed), so it never changes by itself.</summary>
    [JsonPropertyName("autoSamples")] public Dictionary<string, string> AutoSamples { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The samples the user picked for each lane, for the whole song. Lanes not listed play the closest one-shot.</summary>
    [JsonPropertyName("laneSamples")] public Dictionary<string, List<string>> LaneSamples { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Song and drum levels and each lane's, as slider positions (not part of the undo history).</summary>
    [JsonPropertyName("levels")] public Dictionary<string, double>? Levels { get; set; }
    /// <summary>Autofills in the order they were run; each one's window and the earlier ones' windows stay as they were.</summary>
    [JsonPropertyName("autofills")] public List<AutofillRun> Autofills { get; set; } = [];

    public static RefineFile Load(string path)
    {
        var file = JsonSerializer.Deserialize<RefineFile>(File.ReadAllText(path), ReadOptions)
                   ?? throw new InvalidDataException($"{path} is empty.");
        var allSamples = (file.Sections?.SelectMany(s => s.Samples) ?? []).Concat(file.Samples ?? []);
        foreach (var (lane, paths) in allSamples)
        {
            if (!LaneTypes.LaneNames.Contains(lane, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"{path}: unknown lane '{lane}'. Lanes: {string.Join(", ", LaneTypes.LaneNames)}.");
            foreach (string sample in paths)
                if (!File.Exists(sample))
                    throw new FileNotFoundException($"{path}: sample for '{lane}' not found.", sample);
        }
        if (file.Sections is { Count: > 0 })
            _ = new SongSections(file.Sections.Select(s => new Section(s.FirstBar, s.LastBar, s.Name)));   // validates
        return file;
    }

    public void Save(string path) => File.WriteAllText(path, ToJson());

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);

    /// <summary>Reads a saved state back (an undo step); files are not checked, they were when it was saved.</summary>
    public static RefineFile Parse(string json) =>
        JsonSerializer.Deserialize<RefineFile>(json, ReadOptions) ?? throw new InvalidDataException("Empty project state.");

    [JsonIgnore]
    public bool HasSamples => (Samples?.Values.Any(v => v.Count > 0) ?? false)
                              || (Sections?.Any(s => s.Samples.Values.Any(v => v.Count > 0)) ?? false);

    /// <summary>The sections as seconds on this song's grid (one whole-song section for the legacy form).</summary>
    public List<SectionPlan> ToPlan(BeatGrid grid, double durationSeconds)
    {
        if (Sections is not { Count: > 0 })
        {
            var samples = (Samples ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);
            return [new SectionPlan("Song", double.MinValue, double.MaxValue, samples)];
        }
        return Sections.Select(s =>
        {
            var (start, end) = new Section(s.FirstBar, s.LastBar, s.Name).Span(grid);
            if (s == Sections[0]) start = double.MinValue;        // the first section also covers any pickup
            if (s == Sections[^1]) end = Math.Max(end, durationSeconds + 1);
            return new SectionPlan(s.Name, start, end,
                s.Samples.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase),
                s.Thresholds);
        }).ToList();
    }
}
