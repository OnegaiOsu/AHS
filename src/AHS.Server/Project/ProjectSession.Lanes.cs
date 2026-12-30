using HSAssist.Core.IO;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>The project's lanes (instruments) and what each plays.</summary>
public sealed partial class ProjectSession
{
    // ---- Instruments -------------------------------------------------------------------------

    /// <summary>A lane type for sounds that are none of the eight drum lanes (shaker, cowbell, FX, ...).</summary>
    public const string Perc = "perc";
    private const int PercNote = 54;     // General MIDI tambourine; the user can give the lane its own

    /// <summary>The project's lanes in the user's order (every drum lane in a project from before lanes were added one by one).</summary>
    public IReadOnlyList<InstrumentEntry> Lanes =>
        Refine.InstrumentLanes
        ?? (Refine.Instruments ?? LaneTypes.LaneNames.ToList()).Select(t => new InstrumentEntry { Id = t, Type = t }).ToList();

    public IReadOnlyList<string> Instruments => Lanes.Select(l => l.Id).ToList();

    private InstrumentEntry Entry(string id) =>
        Lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("That lane is gone.");

    public string TypeOf(string id) => Entry(id).Type;

    /// <summary>Whether a lane was added with the default osu! slots of now; one from an older project keeps the ones of then.</summary>
    internal bool HasNewSlots(string id) => Entry(id).Slots is >= InstrumentEntry.NewSlots;

    private static DrumLane DrumLaneOfType(string type) => type == Perc ? DrumLane.MidTom : LaneTypes.DrumLanesOf(type)[0];

    /// <summary>The first lane of a type: the one the transcription's hits and sound groups of that type go to.</summary>
    private string? Primary(string type) => Lanes.FirstOrDefault(l => l.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Id;

    /// <summary>Upgrade only: the lane a transcribed hit belonged to (the first lane of its type, else one whose type covers it).</summary>
    private string? LaneForDetected(DrumLane drum)
    {
        if (Primary(LaneTypes.SampleLaneOf(drum)) is { } exact) return exact;
        return Lanes.FirstOrDefault(l => l.Type != Perc && LaneTypes.DrumLanesOf(l.Type).Contains(drum))?.Id;
    }

    /// <summary>
    /// Adds a lane of a type (kick, snare, ..., or perc for any other sound). A second lane of a type is
    /// a duplicate with its own sample, hits and note: kick-2, kick-3, ... It starts empty: an id a deleted lane left
    /// something under (undo needs it) is passed over, and the lane then has the name the free id would have shown.
    /// </summary>
    public string AddInstrument(string type, string? name = null, int? note = null, string? colour = null)
    {
        type = type.ToLowerInvariant();
        if (type != Perc) _ = LaneTypes.DrumLanesOf(type);
        var left = TrackLeftovers.Keys(this);
        lock (_gate)
        {
            string First(Func<string, bool> taken)
            {
                string at = type;
                for (int n = 2; taken(at); n++) at = $"{type}-{n}";
                return at;
            }
            string id = First(i => left.Contains(i) || Lanes.Any(l => l.Id.Equals(i, StringComparison.OrdinalIgnoreCase)));
            string shown = First(i => Lanes.Any(l => TrackNames.Of(l).Equals(TrackNames.OfId(i), StringComparison.OrdinalIgnoreCase)));
            name = !string.IsNullOrWhiteSpace(name) ? name.Trim() : shown == id ? null : TrackNames.OfId(shown);
            var entry = new InstrumentEntry { Id = id, Type = type, Name = name, Note = note, Colour = colour, Slots = InstrumentEntry.NewSlots };
            Edit(id == type ? $"Add {type}" : $"Add {name ?? id}", () =>
            {
                Refine.InstrumentLanes = [.. Lanes, entry];
                Refine.Instruments = null;
            });
            return id;
        }
    }

    /// <summary>The lanes in a new order (every lane once; a group dragged moves them all); one undo step.</summary>
    public void SetLaneOrder(IReadOnlyList<string> ids)
    {
        var lanes = Lanes.ToList();
        var ordered = ids.Select(id => lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).OfType<InstrumentEntry>().Distinct().ToList();
        if (ordered.Count != lanes.Count || ordered.Select(l => l.Id).SequenceEqual(lanes.Select(l => l.Id))) return;
        Edit("Move lanes", () =>
        {
            Refine.InstrumentLanes = ordered;
            Refine.Instruments = null;
        });
    }

    /// <summary>
    /// A copy of a lane right under it, as Live duplicates a track: its hits, samples, level, note and
    /// colour (its devices, automation, pan and trims are copied by <see cref="LaneCopy"/>). One undo step.
    /// </summary>
    public string DuplicateInstrument(string id)
    {
        var entry = Entry(id);
        var left = TrackLeftovers.Keys(this);      // a deleted lane's hits and devices are not the copy's
        lock (_gate)
        {
            string type = entry.Type, copy = type;
            for (int n = 2; left.Contains(copy) || Lanes.Any(l => l.Id.Equals(copy, StringComparison.OrdinalIgnoreCase)); n++) copy = $"{type}-{n}";
            string label = entry.Name ?? TrackNames.OfId(type);
            int count = Lanes.Count(l => l.Type == type) + 1;
            var added = entry with { Id = copy, Name = $"{label} {count}" };
            Edit($"Duplicate {label}", () =>
            {
                var lanes = Lanes.ToList();
                lanes.Insert(lanes.FindIndex(l => l.Id == entry.Id) + 1, added);
                Refine.InstrumentLanes = lanes;
                Refine.Instruments = null;
                if (Refine.Corrections.TryGetValue(entry.Id, out var hits))
                    Refine.Corrections[copy] = new LaneCorrections { Hits = [.. hits.Hits] };
                if (Refine.LaneSamples.TryGetValue(entry.Id, out var samples)) Refine.LaneSamples[copy] = [.. samples];
                if (Refine.AutoSamples.TryGetValue(entry.Id, out var auto)) Refine.AutoSamples[copy] = auto;
                if (Refine.Levels?.TryGetValue(entry.Id, out double level) == true) Refine.Levels[copy] = level;
            });
            return copy;
        }
    }

    /// <summary>A lane's own colour (#RRGGBB), or null for its type's.</summary>
    public void SetLaneColour(string id, string? colour)
    {
        var entry = Entry(id);
        if (colour is not null && !System.Text.RegularExpressions.Regex.IsMatch(colour, "^#[0-9A-Fa-f]{6}$")) throw new ArgumentException("A colour is #RRGGBB.");
        Edit($"Colour {entry.Name ?? id}", () =>
        {
            Refine.InstrumentLanes = Lanes.Select(l => l.Id != entry.Id ? l : l with { Colour = colour }).ToList();
            Refine.Instruments = null;
        });
    }

    /// <summary>Renames a lane, or gives it its own MIDI note (null: the type's note, shared with other lanes of the type).</summary>
    public void SetInstrument(string id, string? name, int? note)
    {
        var entry = Entry(id);
        if (note is < 0 or > 127) throw new ArgumentException("A MIDI note is 0 to 127.");
        Edit($"Change {entry.Name ?? id}", () =>
        {
            Refine.InstrumentLanes = Lanes.Select(l => l.Id != entry.Id ? l : l with { Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(), Note = note }).ToList();
            Refine.Instruments = null;
        });
    }

    /// <summary>Upgrade only: whether a lane's hits came from the transcription.</summary>
    private bool? LaneDetect(string lane)
    {
        if (Refine.Instruments is null && Refine.InstrumentLanes is null) return true;
        var entry = Lanes.FirstOrDefault(l => l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Type == Perc || Primary(entry.Type) != entry.Id) return false;
        return Refine.Detect.TryGetValue(lane, out bool on) ? on : Refine.AutoDetect;
    }

    /// <summary>Removes a lane; its hits, fixes and sample choice stay saved in the file, and undo brings it back.</summary>
    public void RemoveInstrument(string lane)
    {
        if (!Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) return;
        Edit($"Remove {lane}", () =>
        {
            Refine.InstrumentLanes = Lanes.Where(l => !l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase)).ToList();
            Refine.Instruments = null;
        });
    }

    /// <summary>Song, drum and lane levels: saved with the project, but not undo steps.</summary>
    /// <summary>
    /// The top of a fader (a level is a fader position; its gain is the square): √2, so +6 dB as in
    /// Live, while 1 stays 0 dB (projects saved before keep their levels).
    /// </summary>
    public static readonly double MaxLevel = Math.Sqrt(2);

    public void SetLevels(Dictionary<string, double> levels)
    {
        lock (_gate)
        {
            Refine.Levels = levels.Where(kv => double.IsFinite(kv.Value))
                .ToDictionary(kv => kv.Key, kv => Math.Clamp(kv.Value, 0, MaxLevel));
            Refine.Save(RefinePath);
        }
    }

    // ---- Samples -------------------------------------------------------------------------

    /// <summary>What a lane plays: the user's pick for the whole song, else the pick it was given before (projects from before picks were the user's).</summary>
    public (IReadOnlyList<string> Files, bool Auto) LaneSamples(string lane)
    {
        lock (_gate)
        {
            if (Refine.LaneSamples.TryGetValue(lane, out var files) && files.Count > 0) return (files.TrueForAll(Allowed) ? files : [.. files.Select(f => PathRule.Look(f, OutDir))], false);
            if (Refine.AutoSamples.TryGetValue(lane, out string? fixedPick) && Allowed(fixedPick) && File.Exists(fixedPick)) return ([fixedPick], true);
            return ([], true);
        }
    }

    private bool Allowed(string file) => PathRule.Allows(file, OutDir);

    /// <summary>Every sample file the lanes point at, as far as AHS looks for it.</summary>
    internal List<string> SamplePaths()
    {
        lock (_gate)
            return [.. Refine.LaneSamples.Values.SelectMany(files => files).Concat(Refine.AutoSamples.Values)
                .Where(Allowed).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The lanes play these copies in place of the files they are of: the same sounds, so not an edit to undo.</summary>
    internal void UseSamples(IReadOnlyDictionary<string, string> copies)
    {
        if (copies.Count == 0) return;
        lock (_gate)
        {
            KeptSamples.Replace(Refine, file => copies.GetValueOrDefault(file, file));
            Refine.Save(RefinePath);
        }
    }
}
