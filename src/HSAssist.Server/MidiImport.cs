using HSAssist.Core.Beats;
using NAudio.Midi;

namespace HSAssist.Server;

/// <summary>One channel of a .mid: its name (the file's track name, or the General MIDI instrument), and its notes in ticks.</summary>
public sealed record MidiPart(int Channel, string Name, IReadOnlyList<(long Tick, long Ticks, int Pitch, int Velocity)> Notes)
{
    /// <summary>Channel 10 in General MIDI: drums, a note per drum.</summary>
    public bool Drums => Channel == 10;
}

/// <summary>What a .mid holds, by channel, with what it takes to place it in time.</summary>
public sealed record MidiFileParts(int TicksPerBeat, IReadOnlyList<(long Tick, int MicrosecondsPerBeat)> Tempos, IReadOnlyList<MidiPart> Parts)
{
    /// <summary>The file's own time of a tick, in seconds (its tempo map).</summary>
    public double Seconds(long tick)
    {
        double seconds = 0;
        for (int i = 0; i < Tempos.Count; i++)
        {
            long start = Tempos[i].Tick, end = i + 1 < Tempos.Count ? Tempos[i + 1].Tick : long.MaxValue;
            if (tick <= start) break;
            seconds += (Math.Min(tick, end) - start) / (double)TicksPerBeat * Tempos[i].MicrosecondsPerBeat / 1e6;
        }
        return seconds;
    }
}

/// <summary>How a .mid is brought in.</summary>
/// <param name="Split">One MIDI track per channel (the first on the chosen track, the rest new); else every channel on the chosen track.</param>
/// <param name="DrumsToLanes">Channel 10 becomes hits on the lanes of the matching drums instead of notes.</param>
/// <param name="ByBeats">Notes placed by bar and beat on the song's grid (the file's tempo, changes included, mapped onto it); else by the file's own tempo, in seconds.</param>
/// <param name="FirstNoteAtStart">The first note lands at the start point (a file with empty bars or a pickup); else the file's bar 1 does.</param>
public sealed record MidiImportOptions(bool Split = true, bool DrumsToLanes = true, bool ByBeats = true, bool FirstNoteAtStart = false);

/// <summary>What an import did.</summary>
public sealed record MidiImportResult(int Tracks, int Notes, int Hits, IReadOnlyList<string> UnmatchedDrums);

public static class MidiImport
{
    /// <summary>A .mid by channel: notes, names, the tempo map.</summary>
    public static MidiFileParts Read(string path)
    {
        var midi = new MidiFile(path, false);
        var tempos = midi.Events.SelectMany(track => track).OfType<TempoEvent>()
            .Select(t => (t.AbsoluteTime, t.MicrosecondsPerQuarterNote)).OrderBy(t => t.AbsoluteTime).ToList();
        if (tempos.Count == 0 || tempos[0].AbsoluteTime > 0) tempos.Insert(0, (0, 500_000));
        var notes = new Dictionary<int, List<(long, long, int, int)>>();
        var trackNames = new Dictionary<int, Dictionary<string, int>>();
        var programs = new Dictionary<int, int>();
        foreach (var track in midi.Events)
        {
            string? trackName = track.OfType<TextEvent>().FirstOrDefault(t => t.MetaEventType == MetaEventType.SequenceTrackName)?.Text?.Trim();
            foreach (var e in track)
            {
                if (e is PatchChangeEvent patch && !programs.ContainsKey(patch.Channel)) programs[patch.Channel] = patch.Patch;
                if (e is not NoteOnEvent on || on.Velocity == 0 || on.OffEvent is null) continue;
                if (!notes.TryGetValue(on.Channel, out var list)) notes[on.Channel] = list = [];
                list.Add((on.AbsoluteTime, Math.Max(1, on.OffEvent.AbsoluteTime - on.AbsoluteTime), on.NoteNumber, on.Velocity));
                if (!string.IsNullOrEmpty(trackName))
                {
                    if (!trackNames.TryGetValue(on.Channel, out var names)) trackNames[on.Channel] = names = [];
                    names[trackName] = names.GetValueOrDefault(trackName) + 1;
                }
            }
        }
        var parts = notes.OrderBy(kv => kv.Key).Select(kv =>
        {
            int channel = kv.Key;
            string name = trackNames.TryGetValue(channel, out var names) && names.Count > 0 ? names.MaxBy(n => n.Value).Key
                : channel == 10 ? "Drums"
                : programs.TryGetValue(channel, out int program) ? PatchChangeEvent.GetPatchName(program)
                : $"Channel {channel}";
            return new MidiPart(channel, name, kv.Value.OrderBy(n => n.Item1).ToList());
        }).ToList();
        return new MidiFileParts(midi.DeltaTicksPerQuarterNote, tempos, parts);
    }

    /// <summary>
    /// A part's notes as clip notes from <paramref name="at"/> (seconds, the clip's start): by beats on
    /// the grid from the beat at <paramref name="at"/>, or by the file's seconds. <paramref name="firstTick"/>
    /// is the tick placed at <paramref name="at"/>.
    /// </summary>
    public static List<MidiNote> Place(MidiFileParts file, IEnumerable<(long Tick, long Ticks, int Pitch, int Velocity)> notes, BeatGrid grid,
                                       double at, bool byBeats, long firstTick)
    {
        double atBeat = grid.BeatPosition(at), atSeconds = file.Seconds(firstTick);
        return notes.Select(n =>
        {
            double start, end;
            if (byBeats)
            {
                start = grid.TimeAt(atBeat + (n.Tick - firstTick) / (double)file.TicksPerBeat);
                end = grid.TimeAt(atBeat + (n.Tick + n.Ticks - firstTick) / (double)file.TicksPerBeat);
            }
            else
            {
                start = at + file.Seconds(n.Tick) - atSeconds;
                end = at + file.Seconds(n.Tick + n.Ticks) - atSeconds;
            }
            return new MidiNote(start - at, Math.Max(0.01, end - start), n.Pitch, n.Velocity / 127.0);
        }).ToList();
    }

    /// <summary>General MIDI drum notes to the lane types they are played on.</summary>
    public static string? DrumType(int pitch) => pitch switch
    {
        35 or 36 => "kick",
        37 or 38 or 39 or 40 => pitch == 39 ? "clap" : "snare",
        42 or 44 => "hat",
        46 => "openhat",
        49 or 52 or 55 or 57 => "crash",
        51 or 53 or 59 => "ride",
        41 or 43 or 45 or 47 or 48 or 50 => "tom",
        _ => null,
    };

    /// <summary>
    /// Brings a .mid into the project: its channels as clips (on <paramref name="trackId"/>, and new
    /// tracks when split), the drum channel as hits on matching lanes (one undo step), placed from
    /// <paramref name="at"/> (moved to its bar's downbeat when placing by beats and not the first note).
    /// Returns the MIDI tracks as they now are, and what was done.
    /// </summary>
    public static (List<MidiTrack> Tracks, MidiImportResult Result, string? FirstClip) Import(ProjectSession p, List<MidiTrack> tracks, string trackId,
                                                                                            string path, double at, MidiImportOptions options)
    {
        MidiFileParts file;
        try { file = Read(path); }
        catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException)
        {
            throw new InvalidOperationException($"Could not read it as a MIDI file: {e.Message}", e);
        }
        var parts = file.Parts.ToList();
        if (parts.Count == 0) throw new InvalidOperationException("The MIDI file has no notes.");
        at = Math.Max(0, at);
        if (options.ByBeats && !options.FirstNoteAtStart)
            at = p.Grid.TimeAt(Math.Floor(p.Grid.BeatPosition(at) / p.Grid.BeatsPerBar + 1e-6) * p.Grid.BeatsPerBar);
        long firstTick = options.FirstNoteAtStart ? parts.Min(x => x.Notes[0].Tick) : 0;

        // The drum channel onto the lanes.
        int hits = 0;
        var unmatched = new SortedSet<string>();
        var drumPart = options.DrumsToLanes ? parts.FirstOrDefault(x => x.Drums) : null;
        if (drumPart is not null)
        {
            var lanes = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
            var placed = Place(file, drumPart.Notes, p.Grid, at, options.ByBeats, firstTick);
            for (int i = 0; i < placed.Count; i++)
            {
                int pitch = drumPart.Notes[i].Pitch;
                string? type = DrumType(pitch);
                string? lane = type is null ? null : p.Lanes.FirstOrDefault(l => string.Equals(l.Type, type, StringComparison.OrdinalIgnoreCase))?.Id
                               ?? (type == "clap" ? p.Lanes.FirstOrDefault(l => l.Type == "snare")?.Id : null);
                if (lane is null) { unmatched.Add($"{pitch} ({type ?? "no drum"})"); continue; }
                if (!lanes.TryGetValue(lane, out var times)) lanes[lane] = times = [];
                times.Add(at + placed[i].Time);
            }
            if (lanes.Count > 0) hits = p.AddTake(lanes, $"Import {lanes.Values.Sum(t => t.Count)} drum hits");
            parts.Remove(drumPart);
        }

        // The other channels as clips: all on the chosen track, or one track each.
        int made = 0, notes = 0;
        string? firstClip = null;
        var groups = options.Split ? parts.Select(x => new[] { x }).ToList() : parts.Count > 0 ? [parts.ToArray()] : [];
        for (int g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            string target = trackId;
            if (g > 0)
            {
                var (next, added) = MidiTracks.AddTo(p, tracks, group[0].Name);
                tracks = next;
                target = added.Id;
            }
            else if (options.Split && groups.Count > 1)
                tracks = tracks.Select(t => t.Id == target && t.Clips is not { Count: > 0 } ? t with { Name = group[0].Name } : t).ToList();
            var placed = MidiTracks.Clean(group.SelectMany(x => Place(file, x.Notes, p.Grid, at, options.ByBeats, firstTick)));
            if (placed.Count == 0) continue;
            double end = MidiTracks.BarTime(p.Grid, at + placed.Max(n => n.Time + n.Length), up: true);
            string name = group.Length == 1 ? group[0].Name : Path.GetFileNameWithoutExtension(path);
            tracks = tracks.Select(t =>
            {
                if (t.Id != target) return t;
                var clips = t.Clips ?? [];
                int k = 1;
                while (clips.Any(c => c.Id == $"c{k}")) k++;
                var clip = new MidiClip($"c{k}", at, Math.Max(0.01, end - at), placed, 0, name);
                if (target == trackId) firstClip ??= clip.Id;
                return t with { Clips = MidiTracks.Clean([.. clips.SelectMany(c => MidiTracks.Carve(c, clip.Start, clip.Start + clip.Length)), clip]) };
            }).ToList();
            made++;
            notes += placed.Count;
        }
        return (tracks, new MidiImportResult(made, notes, hits, [.. unmatched]), firstClip);
    }
}
