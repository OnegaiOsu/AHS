using System.Text.Json;
using NAudio.Midi;

namespace HSAssist.Server;

/// <summary>A note on a MIDI track: song time and length in seconds, MIDI pitch, velocity 0..1.</summary>
public sealed record MidiNote(double Time, double Length, int Pitch, double Velocity);

/// <summary>
/// A MIDI track: notes played live by the plug-in instrument on its chain (chains.json under the lane
/// id "midi:&lt;id&gt;", so the device view, windows and presets work as for a lane). For trying
/// instruments such as Serum against the song; it is not part of the osu! export.
/// </summary>
public sealed record MidiTrack(string Id, string Name, List<MidiNote> Notes, bool Muted = false)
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
            return File.Exists(path) ? JsonSerializer.Deserialize<MidiFileModel>(File.ReadAllText(path), Json) ?? new([]) : new([]);
        }
        catch (JsonException) { return new([]); }
    }

    private static void Save(ProjectSession p, MidiFileModel model)
    {
        string path = PathOf(p), temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(model, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Clamps and sorts notes (pitch 0-127, velocity 0.01-1, length at least 10 ms).</summary>
    public static List<MidiNote> Clean(IEnumerable<MidiNote> notes) =>
        notes.Where(n => double.IsFinite(n.Time) && double.IsFinite(n.Length))
             .Select(n => new MidiNote(Math.Max(0, n.Time), Math.Max(0.01, n.Length), Math.Clamp(n.Pitch, 0, 127), Math.Clamp(n.Velocity, 0.01, 1)))
             .OrderBy(n => n.Time).ThenBy(n => n.Pitch).ToList();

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
    public sealed record TrackChange(string? Name, List<MidiNote>? Notes, bool? Muted);
    public sealed record ImportRequest(string Path, bool Replace = true);

    public static void MapMidi(this RouteGroupBuilder api)
    {
        api.MapGet("/midi", (AppState s) => s.Session is { } p ? Results.Json(Load(p), Json) : Results.NotFound());

        api.MapPost("/midi", (AppState s, NewTrack request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            return Change(p, tracks =>
            {
                int n = 1;
                while (tracks.Any(t => t.Id == $"m{n}")) n++;
                tracks.Add(new($"m{n}", string.IsNullOrWhiteSpace(request.Name) ? $"MIDI {n}" : request.Name.Trim(), []));
                return tracks;
            });
        });

        api.MapPut("/midi/{id}", (AppState s, string id, TrackChange request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            return Change(p, tracks => tracks.Select(t => t.Id != id ? t : t with
            {
                Name = string.IsNullOrWhiteSpace(request.Name) ? t.Name : request.Name.Trim(),
                Notes = request.Notes is { } notes ? Clean(notes) : t.Notes,
                Muted = request.Muted ?? t.Muted,
            }).ToList());
        });

        api.MapDelete("/midi/{id}", (AppState s, string id) =>
            s.Session is { } p ? Change(p, tracks => tracks.Where(t => t.Id != id).ToList()) : Results.NotFound());

        // A .mid file's notes (every track of it, its tempo map applied) onto this track.
        api.MapPost("/midi/{id}/import", (AppState s, string id, ImportRequest request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            if (!File.Exists(request.Path)) return Results.BadRequest(new { error = "No such MIDI file." });
            List<MidiNote> notes;
            try { notes = Read(request.Path); }
            catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException)
            {
                return Results.BadRequest(new { error = $"Could not read it as a MIDI file: {e.Message}" });
            }
            return Change(p, tracks => tracks.Select(t => t.Id != id ? t : t with { Notes = Clean(request.Replace ? notes : [.. t.Notes, .. notes]) }).ToList());
        });

        // The track as a .mid (480 ticks per beat at 120 BPM, so note times are kept in seconds).
        api.MapPost("/midi/{id}/export", (AppState s, string id) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            var track = Load(p).Tracks.FirstOrDefault(t => t.Id == id);
            if (track is null) return Results.NotFound(new { error = "No such track." });
            string name = string.Concat(track.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            string file = Path.Combine(p.OutDir, "midi", $"{name}.mid");
            Write(file, track);
            return Results.Json(new { file });
        });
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
        foreach (var n in track.Notes)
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
