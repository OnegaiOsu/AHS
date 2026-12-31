using System.Text.Json;
using System.Text.Json.Serialization;
using AHS.Core.Beats;
using AHS.Core.Drums;

namespace AHS.Core.Refinement;

/// <summary>One section in refine.json: bars (1-based, inclusive) and a name.</summary>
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
public sealed record InstrumentEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("note")] public int? Note { get; set; }
    /// <summary>The lane's own colour (#RRGGBB), else its type's.</summary>
    [JsonPropertyName("colour")] public string? Colour { get; set; }
    /// <summary>
    /// Which default osu! sample sets and sounds the lane was added with: <see cref="NewSlots"/>, or null for the ones of before
    /// 0.2.1, which a lane from then keeps.
    /// </summary>
    [JsonPropertyName("slots"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Slots { get; set; }

    public const int NewSlots = 1;
}

public sealed class SectionEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "Section";
    [JsonPropertyName("firstBar")] public int FirstBar { get; set; } = 1;
    [JsonPropertyName("lastBar")] public int LastBar { get; set; } = 1;
}

/// <summary>
/// A project's refine.json: its lanes, sections, each lane's sample and hits, and levels.
/// <code>
/// {
///   "sections": [ { "name": "Intro", "firstBar": 1, "lastBar": 16 }, { "name": "Drop", "firstBar": 17, "lastBar": 48 } ],
///   "instrumentLanes": [ { "id": "kick", "type": "kick" } ],
///   "laneSamples": { "kick": ["D:\...\kick_a.wav"] },
///   "corrections": { "kick": { "hits": [ { "t": 12.34, "v": 0.8 } ] } },
///   "placedOnly": true,
///   "formatVersion": 1
/// }
/// </code>
/// Fields marked "read only" below come from projects of before placed-only hits; their one-time upgrade clears them.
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

    /// <summary>The version of the project's files (0 before versions existed); see AHS.Server.ProjectFormat.</summary>
    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; }
    [JsonPropertyName("sections")] public List<SectionEntry>? Sections { get; set; }
    [JsonPropertyName("corrections")] public SongCorrections Corrections { get; set; } = new();
    /// <summary>Set once the project's hits are all placed hits (projects from before kept detected hits too).</summary>
    [JsonPropertyName("placedOnly")] public bool PlacedOnly { get; set; }

    /// <summary>Imported without stem separation (no GPU work): no stems, the song plays whole.</summary>
    [JsonPropertyName("noStems")] public bool NoStems { get; set; }
    /// <summary>The song this project belongs to (listed on the open screen): the project's own copy.</summary>
    [JsonPropertyName("songPath")] public string? SongPath { get; set; }
    /// <summary>Where the song was imported from (never moved or changed); its folder is searched for hitsounds.</summary>
    [JsonPropertyName("sourcePath")] public string? SourcePath { get; set; }
    /// <summary>SHA-256 of the song's file, so importing the same song again reuses its separated stems.</summary>
    [JsonPropertyName("audioHash")] public string? AudioHash { get; set; }
    /// <summary>
    /// The song starts where osu! starts it (<see cref="AHS.Core.Audio.AudioFile.ReadSong"/>): so for projects made since 0.2.4. In those from before
    /// it starts where it always did, as their hits are placed by that. It stays with the project, also when its song is replaced.
    /// </summary>
    [JsonPropertyName("startsAsOsu"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool StartsAsOsu { get; set; }
    /// <summary>The lanes the user added, in order. Null for projects from before instruments: every lane.</summary>
    [JsonPropertyName("instruments")] public List<string>? Instruments { get; set; }
    /// <summary>The lanes with their types, names and notes (replaces "instruments", which stays readable).</summary>
    [JsonPropertyName("instrumentLanes")] public List<InstrumentEntry>? InstrumentLanes { get; set; }
    /// <summary>The first answer to "auto-detect the whole song?", kept for projects from before it was asked per lane.</summary>
    [JsonPropertyName("autoDetect")] public bool? AutoDetect { get; set; }
    /// <summary>Read only: per lane, whether its hits came from the transcription.</summary>
    [JsonPropertyName("detect")] public Dictionary<string, bool> Detect { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Read only: the one-shot picked automatically for a lane in projects from before picks were the user's.</summary>
    [JsonPropertyName("autoSamples")] public Dictionary<string, string> AutoSamples { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The samples the user picked for each lane, for the whole song.</summary>
    [JsonPropertyName("laneSamples")] public Dictionary<string, List<string>> LaneSamples { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Song and drum levels and each lane's, as slider positions (not part of the undo history).</summary>
    [JsonPropertyName("levels")] public Dictionary<string, double>? Levels { get; set; }
    /// <summary>Autofills in the order they were run; each one's window and the earlier ones' windows stay as they were.</summary>
    [JsonPropertyName("autofills")] public List<AutofillRun> Autofills { get; set; } = [];

    public static RefineFile Load(string path)
    {
        var file = JsonSerializer.Deserialize<RefineFile>(AHS.Core.IO.AtomicFile.ReadAllText(path), ReadOptions)
                   ?? throw new InvalidDataException($"{path} is empty.");
        if (file.Sections is { Count: > 0 })
            _ = new SongSections(file.Sections.Select(s => new Section(s.FirstBar, s.LastBar, s.Name)));   // validates
        return file;
    }

    public void Save(string path) => AHS.Core.IO.AtomicFile.WriteAllText(path, ToJson());

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);

    /// <summary>Reads a saved state back (an undo step); files are not checked, they were when it was saved.</summary>
    public static RefineFile Parse(string json) =>
        JsonSerializer.Deserialize<RefineFile>(json, ReadOptions) ?? throw new InvalidDataException("Empty project state.");

    /// <summary>The sections as seconds on this song's grid (one whole-song section when there are none).</summary>
    public List<SectionPlan> ToPlan(BeatGrid grid, double durationSeconds)
    {
        if (Sections is not { Count: > 0 }) return [new SectionPlan("Song", double.MinValue, double.MaxValue)];
        return Sections.Select(s =>
        {
            var (start, end) = new Section(s.FirstBar, s.LastBar, s.Name).Span(grid);
            if (s == Sections[0]) start = double.MinValue;        // the first section also covers any pickup
            if (s == Sections[^1]) end = Math.Max(end, durationSeconds + 1);
            return new SectionPlan(s.Name, start, end);
        }).ToList();
    }
}
