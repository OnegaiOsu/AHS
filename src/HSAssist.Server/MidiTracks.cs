using System.Text.Json;
using NAudio.Midi;

namespace HSAssist.Server;

/// <summary>A note in a MIDI clip: time from the clip's start and length in seconds, MIDI pitch, velocity 0..1.</summary>
public sealed record MidiNote(double Time, double Length, int Pitch, double Velocity);

/// <summary>
/// A clip on a MIDI track, as in Live: it sits at <see cref="Start"/> for <see cref="Length"/> seconds
/// and plays its notes from its own start. With <see cref="Loop"/> (seconds, above 0) the notes in
/// [0, Loop) repeat until the clip ends. Notes outside what plays (before 0, past the end or the loop)
/// are kept, as Live keeps them when a clip is shortened, so lengthening it brings them back.
/// </summary>
public sealed record MidiClip(string Id, double Start, double Length, List<MidiNote> Notes, double Loop = 0, string? Name = null);

/// <summary>
/// A MIDI track: clips played live by the plug-in instrument on its chain (chains.json under the lane
/// id "midi:&lt;id&gt;", so the device view, windows and presets work as for a lane). For trying
/// instruments such as Serum against the song; it is not part of the osu! export.
/// </summary>
/// <remarks><see cref="Notes"/> is only read: tracks saved before clips had their notes there in song time.</remarks>
public sealed record MidiTrack(string Id, string Name, List<MidiClip>? Clips = null, bool Muted = false, List<MidiNote>? Notes = null)
{
    public string Lane => $"midi:{Id}";
}

public sealed record MidiFileModel(List<MidiTrack> Tracks);

/// <summary>midi.json in the project folder, and the routes that change it (plus .mid import and export).</summary>
public static class MidiTracks
{
    public const string FileName = "midi.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly object Gate = new();

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, FileName);

    public static MidiFileModel Load(ProjectSession p)
    {
        try
        {
            string path = PathOf(p);
            var model = File.Exists(path) ? JsonSerializer.Deserialize<MidiFileModel>(File.ReadAllText(path), Json) ?? new([]) : new([]);
            return new(model.Tracks.Select(t => Upgrade(t, p.Grid)).ToList());
        }
        catch (JsonException) { return new([]); }
    }

    /// <summary>A track from before clips: its notes become one clip over the whole bars they span.</summary>
    public static MidiTrack Upgrade(MidiTrack t, HSAssist.Core.Beats.BeatGrid? grid)
    {
        if (t.Clips is { Count: > 0 } || t.Notes is not { Count: > 0 } old) return t with { Clips = t.Clips ?? [], Notes = null };
        double first = old.Min(n => n.Time), last = old.Max(n => n.Time + n.Length);
        double start = grid is null ? Math.Floor(first) : BarTime(grid, first, up: false);
        double end = grid is null ? Math.Ceiling(last) : BarTime(grid, last, up: true);
        var notes = old.Select(n => n with { Time = n.Time - start }).ToList();
        return t with { Clips = [new("c1", start, Math.Max(0.01, end - start), notes)], Notes = null };
    }

    /// <summary>The start of the bar a time is in, or (up) of the next bar unless the time is on one.</summary>
    public static double BarTime(HSAssist.Core.Beats.BeatGrid grid, double time, bool up)
    {
        double bars = grid.BeatPosition(time) / grid.BeatsPerBar;
        double bar = up ? Math.Ceiling(bars - 1e-6) : Math.Floor(bars + 1e-6);
        return grid.TimeAt(bar * grid.BeatsPerBar);
    }

    /// <summary>
    /// The notes a track plays, in song time: each clip's notes that start inside it, repeated through
    /// it when it loops, cut at the clip's end.
    /// </summary>
    public static List<MidiNote> Played(MidiTrack track)
    {
        var played = new List<MidiNote>();
        foreach (var clip in track.Clips ?? [])
        {
            double span = clip.Loop > 0 ? Math.Min(clip.Loop, clip.Length) : clip.Length;
            var notes = clip.Notes.Where(n => n.Time >= 0 && n.Time < span).ToList();
            if (notes.Count == 0 || span <= 0) continue;
            for (double offset = 0; offset < clip.Length - 1e-9; offset += clip.Loop > 0 ? clip.Loop : double.MaxValue)
            {
                foreach (var n in notes)
                {
                    double at = offset + n.Time;
                    if (at >= clip.Length) continue;
                    played.Add(new(clip.Start + at, Math.Max(0.01, Math.Min(n.Length, clip.Length - at)), n.Pitch, n.Velocity));
                }
                if (clip.Loop <= 0) break;
            }
        }
        return played.OrderBy(n => n.Time).ThenBy(n => n.Pitch).ToList();
    }

    private static void Save(ProjectSession p, MidiFileModel model)
    {
        string path = PathOf(p), temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(model, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Clamps notes (pitch 0-127, velocity 0.01-1, length at least 10 ms). Times may be below 0: hidden by a trimmed start.</summary>
    public static List<MidiNote> Clean(IEnumerable<MidiNote> notes) =>
        notes.Where(n => double.IsFinite(n.Time) && double.IsFinite(n.Length))
             .Select(n => new MidiNote(n.Time, Math.Max(0.01, n.Length), Math.Clamp(n.Pitch, 0, 127), Math.Clamp(n.Velocity, 0.01, 1)))
             .ToList();

    /// <summary>Clips with sane bounds (start at 0 or later, at least 10 ms long, a loop no longer than needed), ordered by start.</summary>
    public static List<MidiClip> Clean(IEnumerable<MidiClip> clips) =>
        clips.Where(c => double.IsFinite(c.Start) && double.IsFinite(c.Length) && !string.IsNullOrWhiteSpace(c.Id))
             .Select(c => c with
             {
                 Start = Math.Max(0, c.Start), Length = Math.Max(0.01, c.Length),
                 Loop = double.IsFinite(c.Loop) && c.Loop > 0.01 ? c.Loop : 0,
                 Notes = Clean(c.Notes ?? []),
             })
             .OrderBy(c => c.Start).ToList();

    private static IResult Change(ProjectSession p, Func<List<MidiTrack>, List<MidiTrack>> change)
    {
        lock (Gate)
        {
            var model = new MidiFileModel(change([.. Load(p).Tracks]));
            Save(p, model);
            return Results.Json(model, Json);
        }
    }

    public sealed record NewTrack(string? Name);
    public sealed record TrackChange(string? Name, List<MidiClip>? Clips, bool? Muted);
    /// <summary>A .mid becomes a new clip at <see cref="At"/> (song seconds), whole bars long.</summary>
    public sealed record ImportRequest(string Path, double At = 0);

    public static void MapMidi(this RouteGroupBuilder api)
    {
        api.MapGet("/midi", (AppState s) => s.Session is { } p ? Results.Json(Load(p), Json) : Results.NotFound());

        api.MapPost("/midi", (AppState s, NewTrack request) =>
            s.Session is { } p ? Change(p, tracks => AddTo(tracks, request.Name).Tracks) : Results.NotFound());

        api.MapPut("/midi/{id}", (AppState s, string id, TrackChange request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            return Change(p, tracks => tracks.Select(t => t.Id != id ? t : t with
            {
                Name = string.IsNullOrWhiteSpace(request.Name) ? t.Name : request.Name.Trim(),
                Clips = request.Clips is { } clips ? Clean(clips) : t.Clips,
                Muted = request.Muted ?? t.Muted,
            }).ToList());
        });

        api.MapDelete("/midi/{id}", (AppState s, string id) =>
            s.Session is { } p ? Change(p, tracks => tracks.Where(t => t.Id != id).ToList()) : Results.NotFound());

        // A .mid file's notes (every track of it, its tempo map applied) as a new clip on this track.
        api.MapPost("/midi/{id}/import", (AppState s, string id, ImportRequest request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try { return Results.Json(Import(p, id, request.Path, request.At), Json); }
            catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
        });

        // The track as a .mid (480 ticks per beat at 120 BPM, so note times are kept in seconds).
        api.MapPost("/midi/{id}/export", (AppState s, string id) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try { return Results.Json(new { file = Export(p, id) }); }
            catch (InvalidOperationException e) { return Results.NotFound(new { error = e.Message }); }
        });
    }

    /// <summary>Writes every track (the app keeps its own undo history and saves the whole file).</summary>
    public static void SaveAll(ProjectSession p, List<MidiTrack> tracks)
    {
        lock (Gate) Save(p, new MidiFileModel(tracks.Select(t => t with { Clips = Clean(t.Clips ?? []) }).ToList()));
    }

    /// <summary>A new, empty track ("MIDI n") at the end; returns the tracks and the new one.</summary>
    public static (List<MidiTrack> Tracks, MidiTrack Added) AddTo(List<MidiTrack> tracks, string? name = null)
    {
        int n = 1;
        while (tracks.Any(t => t.Id == $"m{n}")) n++;
        var added = new MidiTrack($"m{n}", string.IsNullOrWhiteSpace(name) ? $"MIDI {n}" : name.Trim(), []);
        tracks.Add(added);
        return (tracks, added);
    }

    /// <summary>A .mid as a new clip at <paramref name="at"/>, whole bars long; clips under it are cut back, as in Live.</summary>
    public static MidiFileModel Import(ProjectSession p, string id, string path, double at)
    {
        if (!File.Exists(path)) throw new InvalidOperationException("No such MIDI file.");
        List<MidiNote> notes;
        try { notes = Read(path); }
        catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException)
        {
            throw new InvalidOperationException($"Could not read it as a MIDI file: {e.Message}", e);
        }
        if (notes.Count == 0) throw new InvalidOperationException("The MIDI file has no notes.");
        at = Math.Max(0, at);
        double end = BarTime(p.Grid, at + notes.Max(n => n.Time + n.Length), up: true);
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        lock (Gate)
        {
            var model = new MidiFileModel(Load(p).Tracks.Select(t =>
            {
                if (t.Id != id) return t;
                var clips = t.Clips ?? [];
                int k = 1;
                while (clips.Any(c => c.Id == $"c{k}")) k++;
                var clip = new MidiClip($"c{k}", at, Math.Max(0.01, end - at), Clean(notes), 0, name);
                return t with { Clips = Clean([.. clips.SelectMany(c => Carve(c, clip.Start, clip.Start + clip.Length)), clip]) };
            }).ToList());
            Save(p, model);
            return model;
        }
    }

    /// <summary>What the track plays, as a .mid in the project's midi folder; returns the file.</summary>
    public static string Export(ProjectSession p, string id)
    {
        var track = Load(p).Tracks.FirstOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("No such track.");
        string name = string.Concat(track.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string file = Path.Combine(p.OutDir, "midi", $"{name}.mid");
        Write(file, track);
        return file;
    }

    /// <summary>
    /// What is left of a clip with [from, to) taken out: itself, a shorter one, two parts, or none.
    /// A part that starts later plays on from where it was (its notes move back by the cut, a loop keeps its phase).
    /// </summary>
    public static IEnumerable<MidiClip> Carve(MidiClip c, double from, double to)
    {
        double end = c.Start + c.Length;
        if (to <= c.Start + 1e-9 || from >= end - 1e-9) { yield return c; yield break; }
        if (from > c.Start + 1e-9) yield return c with { Length = from - c.Start };
        if (to < end - 1e-9) yield return Shift(c with { Id = c.Id + "b" }, to - c.Start) with { Start = to, Length = end - to };
    }

    /// <summary>The clip's content moved earlier by <paramref name="by"/> seconds (a later start, the notes staying where they sound).</summary>
    public static MidiClip Shift(MidiClip c, double by)
    {
        if (c.Loop <= 0) return c with { Notes = c.Notes.Select(n => n with { Time = n.Time - by }).ToList() };
        // Wrapped into [0, Loop); a value a hair under the loop's end is its start (no float drift).
        double Wrap(double t) { double w = ((t % c.Loop) + c.Loop) % c.Loop; return w > c.Loop - 1e-6 ? 0 : w; }
        double phase = Wrap(by);
        return c with
        {
            Notes = c.Notes.Where(n => n.Time >= 0 && n.Time < c.Loop).Select(n => n with { Time = Wrap(n.Time - phase) }).ToList(),
        };
    }

    /// <summary>All note-ons with their note-offs, in seconds through the file's tempo changes.</summary>
    public static List<MidiNote> Read(string path)
    {
        var midi = new MidiFile(path, false);
        int ppq = midi.DeltaTicksPerQuarterNote;
        var tempos = midi.Events.SelectMany(track => track).OfType<TempoEvent>()
            .Select(t => (t.AbsoluteTime, t.MicrosecondsPerQuarterNote)).OrderBy(t => t.AbsoluteTime).ToList();
        if (tempos.Count == 0 || tempos[0].AbsoluteTime > 0) tempos.Insert(0, (0, 500_000));
        double Seconds(long tick)
        {
            double seconds = 0;
            for (int i = 0; i < tempos.Count; i++)
            {
                long start = tempos[i].AbsoluteTime, end = i + 1 < tempos.Count ? tempos[i + 1].AbsoluteTime : long.MaxValue;
                if (tick <= start) break;
                seconds += (Math.Min(tick, end) - start) / (double)ppq * tempos[i].MicrosecondsPerQuarterNote / 1e6;
            }
            return seconds;
        }
        var notes = new List<MidiNote>();
        foreach (var track in midi.Events)
            foreach (var e in track.OfType<NoteOnEvent>())
            {
                if (e.Velocity == 0 || e.OffEvent is null) continue;
                double start = Seconds(e.AbsoluteTime), end = Seconds(e.OffEvent.AbsoluteTime);
                notes.Add(new(start, Math.Max(0.01, end - start), e.NoteNumber, e.Velocity / 127.0));
            }
        return notes;
    }

    public static void Write(string path, MidiTrack track)
    {
        const int ppq = 480;
        const double ticksPerSecond = ppq * 2.0;             // 120 BPM
        var events = new MidiEventCollection(1, ppq);
        events.AddTrack();
        events[0].Add(new TempoEvent(500_000, 0));
        foreach (var n in Played(track))
        {
            long on = (long)Math.Round(n.Time * ticksPerSecond), off = Math.Max(on + 1, (long)Math.Round((n.Time + n.Length) * ticksPerSecond));
            events[0].Add(new NoteOnEvent(on, 1, n.Pitch, Math.Clamp((int)Math.Round(n.Velocity * 127), 1, 127), (int)(off - on)));
            events[0].Add(new NoteEvent(off, 1, MidiCommandCode.NoteOff, n.Pitch, 0));
        }
        long last = events[0].Count == 0 ? 0 : events[0].Max(e => e.AbsoluteTime);
        events[0].Add(new MetaEvent(MetaEventType.EndTrack, 0, last));
        events.PrepareForExport();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        MidiFile.Export(path, events);
    }
}
