using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;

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
        ?? throw new ArgumentException($"No lane '{id}' in this project.");

    public string TypeOf(string id) => Entry(id).Type;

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
    /// a duplicate with its own sample, hits and note: kick-2, kick-3, ...
    /// </summary>
    public string AddInstrument(string type, string? name = null, int? note = null, string? colour = null)
    {
        type = type.ToLowerInvariant();
        if (type != Perc) _ = LaneTypes.DrumLanesOf(type);
        lock (_gate)
        {
            string id = type;
            for (int n = 2; Lanes.Any(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase)); n++) id = $"{type}-{n}";
            var entry = new InstrumentEntry { Id = id, Type = type, Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(), Note = note, Colour = colour };
            Edit(id == type ? $"Add {type}" : $"Add {entry.Name ?? id}", () =>
            {
                Refine.InstrumentLanes = [.. Lanes, entry];
                Refine.Instruments = null;
            });
            return id;
        }
    }

    /// <summary>A second lane of the same type, named after the first ("Kick 2").</summary>
    /// <summary>A lane moved to another place in the arrangement (drag its head); one undo step.</summary>
    public void MoveLane(string id, int index)
    {
        var entry = Entry(id);
        var lanes = Lanes.ToList();
        int from = lanes.FindIndex(l => l.Id == entry.Id);
        index = Math.Clamp(index, 0, lanes.Count - 1);
        if (from == index) return;
        Edit($"Move {entry.Name ?? id}", () =>
        {
            lanes.RemoveAt(from);
            lanes.Insert(index, entry);
            Refine.InstrumentLanes = lanes;
            Refine.Instruments = null;
        });
    }

    public string DuplicateInstrument(string id)
    {
        var entry = Entry(id);
        int n = Lanes.Count(l => l.Type == entry.Type) + 1;
        return AddInstrument(entry.Type, entry.Name is { } name ? $"{name} {n}" : null, entry.Note, entry.Colour);
    }

    /// <summary>A lane's own colour (#RRGGBB), or null for its type's.</summary>
    public void SetLaneColour(string id, string? colour)
    {
        var entry = Entry(id);
        if (colour is not null && !System.Text.RegularExpressions.Regex.IsMatch(colour, "^#[0-9A-Fa-f]{6}$")) throw new ArgumentException("A colour is #RRGGBB.");
        Edit($"Colour {entry.Name ?? id}", () =>
        {
            Refine.InstrumentLanes = Lanes.Select(l => l.Id != entry.Id ? l
                : new InstrumentEntry { Id = l.Id, Type = l.Type, Name = l.Name, Note = l.Note, Colour = colour }).ToList();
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
            Refine.InstrumentLanes = Lanes.Select(l => l.Id != entry.Id ? l
                : new InstrumentEntry { Id = l.Id, Type = l.Type, Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(), Note = note, Colour = l.Colour }).ToList();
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
            if (Refine.LaneSamples.TryGetValue(lane, out var files) && files.Count > 0) return (files, false);
            if (Refine.AutoSamples.TryGetValue(lane, out string? fixedPick) && File.Exists(fixedPick)) return ([fixedPick], true);
            return ([], true);
        }
    }
}
