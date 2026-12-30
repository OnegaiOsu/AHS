using HSAssist.Core.Beats;
using NAudio.Midi;

namespace HSAssist.Server;

/// <summary>One channel of a .mid's track: its name (the track's, or the General MIDI instrument), and its notes in ticks.</summary>
/// <param name="Drums">It seems to hold drums, a note per drum: channel 10 in General MIDI. The user can say otherwise.</param>
public sealed record MidiPart(int Track, int Channel, string Name, bool Drums, IReadOnlyList<(long Tick, long Ticks, int Pitch, int Velocity)> Notes);

/// <summary>What a .mid holds, by track and channel, with what it takes to place it in time.</summary>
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
/// <param name="Split">One MIDI track per part (the first on the chosen track, the rest new); else all of them on the chosen track.</param>
/// <param name="Parts">The ones to bring in, by their place in <see cref="MidiFileParts.Parts"/> (null: all).</param>
/// <param name="Drums">Those of them that become hits on the lanes of the matching drums instead of notes (null: the ones that seem to hold drums).</param>
/// <param name="ByBeats">Notes placed by bar and beat on the song's grid (the file's tempo, changes included, mapped onto it); else by the file's own tempo, in seconds.</param>
/// <param name="FirstNoteAtStart">The first note lands at the start point (a file with empty bars or a pickup); else the file's bar 1 does.</param>
public sealed record MidiImportOptions(bool Split = true, IReadOnlySet<int>? Parts = null, IReadOnlySet<int>? Drums = null, bool ByBeats = true, bool FirstNoteAtStart = false);

/// <summary>What an import did.</summary>
public sealed record MidiImportResult(int Tracks, int Notes, int Hits, IReadOnlyList<string> UnmatchedDrums);

public static class MidiImport
{
    /// <summary>
    /// A .mid by track and channel: notes, names, the tempo map. A file has only 16 channels, so tracks can share one; an old
    /// file with a single track has all of its channels on that.
    /// </summary>
    public static MidiFileParts Read(string path) => FromFile(path, PartsOf);

    /// <summary>
    /// What is in a .mid. One that is damaged, or none, throws an <see cref="InvalidDataException"/> that says so: the reader takes every
    /// length and number in a file at its word, so a damaged one ends in an error of any kind, too large an array among them.
    /// </summary>
    internal static T FromFile<T>(string path, Func<MidiFile, T> what)
    {
        try
        {
            var midi = new MidiFile(path, false);
            if (midi.DeltaTicksPerQuarterNote >= 0x8000) throw new InvalidDataException("It counts video frames, not beats.");
            if (midi.DeltaTicksPerQuarterNote == 0) throw new InvalidDataException(Damaged);
            return what(midi);
        }
        catch (Exception e) when (e is not (InvalidDataException or IOException or UnauthorizedAccessException) or EndOfStreamException) { throw new InvalidDataException(Damaged, e); }
    }
    private const string Damaged = "It is damaged or not a MIDI file.";

    private static MidiFileParts PartsOf(MidiFile midi)
    {
        var tempos = midi.Events.SelectMany(track => track).OfType<TempoEvent>()
            .Select(t => (t.AbsoluteTime, t.MicrosecondsPerQuarterNote)).OrderBy(t => t.AbsoluteTime).ToList();
        if (tempos.Count == 0 || tempos[0].AbsoluteTime > 0) tempos.Insert(0, (0, 500_000));
        // The first instrument of a channel, for tracks that name none themselves.
        var programs = midi.Events.SelectMany(track => track).OfType<PatchChangeEvent>().OrderBy(e => e.AbsoluteTime).GroupBy(e => e.Channel).ToDictionary(g => g.Key, g => g.First().Patch);
        var parts = new List<MidiPart>();
        int number = 0;
        foreach (var track in midi.Events)
        {
            number++;
            string? trackName = track.OfType<TextEvent>().FirstOrDefault(t => t.MetaEventType == MetaEventType.SequenceTrackName)?.Text?.Trim();
            var channels = track.OfType<NoteOnEvent>().Where(on => on.Velocity > 0 && on.OffEvent is not null).GroupBy(on => on.Channel).OrderBy(g => g.Key).ToList();
            foreach (var channel in channels)
            {
                int? program = track.OfType<PatchChangeEvent>().FirstOrDefault(e => e.Channel == channel.Key)?.Patch ?? (programs.TryGetValue(channel.Key, out int patch) ? patch : null);
                // A track's name says what it plays only when it plays one thing.
                string name = channels.Count == 1 && !string.IsNullOrEmpty(trackName) ? trackName
                    : channel.Key == 10 ? "Drums" : program is { } known ? PatchChangeEvent.GetPatchName(known) : $"Channel {channel.Key}";
                parts.Add(new MidiPart(number, channel.Key, name, channel.Key == 10,
                    [.. channel.Select(on => (on.AbsoluteTime, Math.Max(1, on.OffEvent.AbsoluteTime - on.AbsoluteTime), on.NoteNumber, on.Velocity)).OrderBy(n => n.AbsoluteTime)]));
            }
        }
        if (CountedUp(parts)) parts = [.. parts.Select(x => x with { Drums = false })];
        return new MidiFileParts(midi.DeltaTicksPerQuarterNote, tempos, parts);
    }

    /// <summary>
    /// The channels only count the tracks: 1 to 16, then 1 again, as a program that ignores them writes them. Channel 10 is then
    /// whatever was the tenth track.
    /// </summary>
    private static bool CountedUp(List<MidiPart> parts) =>
        parts.Count > 16 && parts.Zip(parts.Skip(1)).Count(x => x.Second.Track != x.First.Track && x.Second.Channel == x.First.Channel % 16 + 1) >= 0.8 * (parts.Count - 1);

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
    /// Brings a .mid into the project: its parts as clips (the first on <paramref name="trackId"/>, or on a new
    /// track without one; new tracks for the rest when split), drums as hits on matching lanes (one undo step), placed from
    /// <paramref name="at"/> (moved to its bar's downbeat when placing by beats and not the first note).
    /// Returns the MIDI tracks as they now are, what was done, and the first clip with its track.
    /// </summary>
    public static (List<MidiTrack> Tracks, MidiImportResult Result, (string Track, string Clip)? First) Import(ProjectSession p, List<MidiTrack> tracks, string? trackId,
                                                                                            string path, double at, MidiImportOptions options)
    {
        var file = Read(path);
        if (file.Parts.Count == 0) throw new InvalidOperationException("The MIDI file has no notes.");
        var chosen = file.Parts.Select((part, i) => (Part: part, Drums: options.Drums?.Contains(i) ?? part.Drums, In: options.Parts?.Contains(i) ?? true)).Where(x => x.In).ToList();
        if (chosen.Count == 0) throw new InvalidOperationException("No track of the MIDI file is ticked.");
        at = Math.Max(0, at);
        if (options.ByBeats && !options.FirstNoteAtStart)
            at = p.Grid.TimeAt(Math.Floor(p.Grid.BeatPosition(at) / p.Grid.BeatsPerBar + 1e-6) * p.Grid.BeatsPerBar);
        long firstTick = options.FirstNoteAtStart ? chosen.Min(x => x.Part.Notes[0].Tick) : 0;

        // Drums onto the lanes.
        int hits = 0;
        var unmatched = new SortedSet<string>();
        var lanes = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (drums, _, _) in chosen.Where(x => x.Drums))
        {
            var placed = Place(file, drums.Notes, p.Grid, at, options.ByBeats, firstTick);
            for (int i = 0; i < placed.Count; i++)
            {
                int pitch = drums.Notes[i].Pitch;
                string? type = DrumType(pitch);
                string? lane = type is null ? null : p.Lanes.FirstOrDefault(l => string.Equals(l.Type, type, StringComparison.OrdinalIgnoreCase))?.Id
                               ?? (type == "clap" ? p.Lanes.FirstOrDefault(l => l.Type == "snare")?.Id : null);
                if (lane is null) { unmatched.Add($"{pitch} ({type ?? "no drum"})"); continue; }
                if (!lanes.TryGetValue(lane, out var times)) lanes[lane] = times = [];
                times.Add(at + placed[i].Time);
            }
        }
        if (lanes.Count > 0) hits = p.AddTake(lanes, $"Import {lanes.Values.Sum(t => t.Count)} drum hits");

        // The others as clips: all on the chosen track, or one track each.
        int made = 0, notes = 0;
        (string Track, string Clip)? first = null;
        var parts = chosen.Where(x => !x.Drums).Select(x => x.Part).ToList();
        var groups = options.Split ? parts.Select(x => new[] { x }).ToList() : parts.Count > 0 ? [parts.ToArray()] : [];
        for (int g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            string target;
            if (g > 0 || trackId is null)
            {
                var (next, added) = MidiTracks.AddTo(p, tracks, group.Length == 1 ? group[0].Name : null);
                tracks = next;
                target = added.Id;
            }
            else
            {
                target = trackId;
                if (options.Split && groups.Count > 1) tracks = tracks.Select(t => t.Id == target && t.Clips is not { Count: > 0 } ? t with { Name = group[0].Name } : t).ToList();
            }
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
                first ??= (target, clip.Id);
                return t with { Clips = MidiTracks.Clean([.. clips.SelectMany(c => MidiTracks.Carve(c, clip.Start, clip.Start + clip.Length)), clip]) };
            }).ToList();
            made++;
            notes += placed.Count;
        }
        return (tracks, new MidiImportResult(made, notes, hits, [.. unmatched]), first);
    }
}
