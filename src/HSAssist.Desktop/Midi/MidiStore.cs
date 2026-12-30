using HSAssist.Server;

namespace HSAssist.Desktop.Midi;

/// <summary>
/// The project's MIDI tracks (midi.json) as the app edits them: kept in memory, written after each
/// edit (live playback follows the file, and so does the project's undo history), the selected clip,
/// and a version for redrawing.
/// </summary>
public sealed class MidiStore(Studio studio)
{
    public List<MidiTrack> Tracks { get; private set; } = [];
    /// <summary>
    /// The project the tracks are of: they are saved there and nowhere else. The next one is open (<see cref="Studio.Project"/>) a moment
    /// before its tracks are read.
    /// </summary>
    private ProjectSession? _project;
    /// <summary>The selected clip: its track and id.</summary>
    /// <summary>The clip open in the piano roll; another clip clicked opens that one.</summary>
    public (string Track, string Clip)? Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; SelectionChanged?.Invoke(); }
    }
    private (string Track, string Clip)? _selected;
    public event Action? SelectionChanged;
    public int Version { get; private set; }
    public event Action? Changed;

    public static string LaneOf(string trackId) => $"midi:{trackId}";
    public static string? TrackOf(string? lane) => lane is not null && lane.StartsWith("midi:", StringComparison.Ordinal) ? lane[5..] : null;

    public void Load()
    {
        _project = studio.Project;
        Tracks = _project is { } p ? MidiTracks.Load(p).Tracks.Select(t => t with { Clips = t.Clips ?? [] }).ToList() : [];
        Selected = null;
        Bump();
    }

    /// <summary>The tracks read again from midi.json (the app's undo put an earlier state back); the selection stays if it still exists.</summary>
    public void Reload()
    {
        _project = studio.Project;
        Tracks = _project is { } p ? MidiTracks.Load(p).Tracks.Select(t => t with { Clips = t.Clips ?? [] }).ToList() : [];
        if (Selected is { } s && Clip(s.Track, s.Clip) is null) Selected = null;
        Bump();
    }

    private void Bump() { Version++; Changed?.Invoke(); }

    private void Write()
    {
        if (_project is { } p) MidiTracks.SaveAll(p, Tracks);
        Bump();
    }

    /// <summary>Just before an edit (or a drag): what was changed before it is a step of its own.</summary>
    public void Checkpoint() => studio.History.Commit();

    public MidiTrack? Track(string id) => Tracks.FirstOrDefault(t => t.Id == id);
    public MidiClip? Clip(string track, string clip) => Track(track)?.Clips?.FirstOrDefault(c => c.Id == clip);
    public MidiClip? SelectedClip => Selected is { } s ? Clip(s.Track, s.Clip) : null;

    /// <summary>A track's clips (no undo step: call <see cref="Checkpoint"/> first).</summary>
    public void SetClips(string track, List<MidiClip> clips, bool save = true)
    {
        Tracks = Tracks.Select(t => t.Id == track ? t with { Clips = [.. clips.OrderBy(c => c.Start)] } : t).ToList();
        if (save) Write(); else Bump();
    }

    public void SetClip(string track, MidiClip clip, bool save = true) =>
        SetClips(track, [.. (Track(track)?.Clips ?? []).Select(c => c.Id == clip.Id ? clip : c)], save);

    public MidiTrack Add()
    {
        if (_project is not { } p) throw new InvalidOperationException("No project is open.");
        Checkpoint();
        var (tracks, added) = MidiTracks.AddTo(p, [.. Tracks]);
        Tracks = tracks;
        Write();
        return added;
    }

    /// <summary>
    /// A copy of a track right under it, as Live duplicates a track: its clips and notes, colour and
    /// level; its instrument, devices, automation and pan come along through <see cref="LaneCopy"/>. One undo step.
    /// </summary>
    public MidiTrack? Duplicate(string id)
    {
        if (Track(id) is not { } track || _project is not { } p) return null;
        Checkpoint();
        var copy = track with { Id = TrackLeftovers.NewMidiId(p, Tracks), Name = $"{track.Name} copy", Frozen = false };
        var list = Tracks.ToList();
        list.Insert(list.FindIndex(t => t.Id == id) + 1, copy);
        Tracks = list;
        string from = LaneOf(id), to = LaneOf(copy.Id);
        LaneCopy.Copy(p, from, to);
        if (p.Refine.Levels?.TryGetValue(from, out double level) == true) studio.SetLevel(to, level);
        Write();
        return copy;
    }

    /// <summary>
    /// A clip once more, right after itself and selected, with the track's automation under it: volume, pan, pitch and every device's
    /// curves, in place of what they had there. One undo step. Returns how many curves went along.
    /// </summary>
    public int DuplicateClip(string track, string clip)
    {
        if (_project is not { } p || Track(track) is not { } on || Clip(track, clip) is not { } own) return 0;
        var copy = own with { Id = NewId(on), Start = own.Start + own.Length };
        string lane = LaneOf(track);
        var chain = Chains.Read(p).Of(lane);
        var automation = AutomationCopy.Range(p.OutDir, AutomationEndpoints.Read(p), chain, lane, own.Start, copy.Start);
        int curves = 0;
        studio.History.Join(() =>
        {
            SetClips(track, Place(on, copy));
            AutomationEndpoints.Change(p, file => (curves = automation.PasteAt(file, p.OutDir, lane, chain, copy.Start).Curves) > 0);
        });
        Selected = (track, copy.Id);
        if (curves > 0) studio.Changed();
        return curves;
    }

    public void Remove(string id) { Checkpoint(); Tracks = Tracks.Where(t => t.Id != id).ToList(); Write(); }
    public void Rename(string id, string name) { Checkpoint(); Tracks = Tracks.Select(t => t.Id == id ? t with { Name = name } : t).ToList(); Write(); }
    /// <summary>Frozen (its rendered audio plays) or not; the audio stays on disk either way.</summary>
    public void SetFrozen(string id, bool frozen) { Tracks = Frozen(Tracks, id, frozen); Write(); }

    /// <summary>The same for a track of a project that may not be the open one any more. False: that has no such track now.</summary>
    public bool SetFrozen(ProjectSession p, string id, bool frozen)
    {
        // Opened again meanwhile it is another session of the same folder.
        if (_project is { } here && Path.GetFullPath(here.OutDir).Equals(Path.GetFullPath(p.OutDir), StringComparison.OrdinalIgnoreCase))
        {
            if (Track(id) is null) return false;
            SetFrozen(id, frozen);
            return true;
        }
        var tracks = MidiTracks.Load(p).Tracks;
        if (tracks.All(t => t.Id != id)) return false;
        MidiTracks.SaveAll(p, Frozen(tracks, id, frozen));
        return true;
    }

    private static List<MidiTrack> Frozen(List<MidiTrack> tracks, string id, bool frozen) => [.. tracks.Select(t => t.Id == id ? t with { Frozen = frozen } : t)];

    /// <summary>The track's colour (#RRGGBB; null: the MIDI colour), one undo step.</summary>
    public void SetColour(string id, string? hex) { Checkpoint(); Tracks = Tracks.Select(t => t.Id == id ? t with { Colour = hex } : t).ToList(); Write(); }

    /// <summary>The tracks in a new order (a group dragged moves them all), one undo step.</summary>
    public void Reorder(IReadOnlyList<string> ids)
    {
        var ordered = ids.Select(Track).OfType<MidiTrack>().Distinct().ToList();
        if (ordered.Count != Tracks.Count || ordered.Select(t => t.Id).SequenceEqual(Tracks.Select(t => t.Id))) return;
        Checkpoint();
        Tracks = ordered;
        Write();
    }

    public void Mute(string id) { Tracks = Tracks.Select(t => t.Id == id ? t with { Muted = !t.Muted } : t).ToList(); Write(); }

    /// <summary>
    /// A .mid by track and channel (one undo step, clips and drum hits), on new MIDI tracks when <paramref name="track"/> is null: see
    /// <see cref="MidiImport.Import"/>. Returns what was done, and the track its first clip is on.
    /// </summary>
    public (MidiImportResult Result, string? Track) Import(string? track, string path, double at, MidiImportOptions options)
    {
        if (_project is not { } p) throw new InvalidOperationException("No project is open.");
        Checkpoint();
        var (tracks, result, first) = MidiImport.Import(p, [.. Tracks], track, path, at, options);
        Tracks = tracks.Select(t => t with { Clips = t.Clips ?? [] }).ToList();
        Write();
        if (first is { } clip) Selected = clip;
        if (result.Hits > 0) studio.Changed();
        return (result, first?.Track);
    }

    /// <summary>A .mid as a new clip at <paramref name="at"/> (an undo step).</summary>
    public void Import(string track, string path, double at)
    {
        if (_project is not { } p) return;
        Checkpoint();
        Tracks = MidiTracks.Import(p, track, path, at).Tracks.Select(t => t with { Clips = t.Clips ?? [] }).ToList();
        var added = Track(track)?.Clips?.FirstOrDefault(c => Math.Abs(c.Start - Math.Max(0, at)) < 0.001);
        if (added is not null) Selected = (track, added.Id);
        Bump();
    }

    // ---- Clip arithmetic (as Live: a clip that lands on others cuts them back) ------------------

    public static string NewId(MidiTrack track)
    {
        int n = 1;
        while ((track.Clips ?? []).Any(c => c.Id == $"c{n}")) n++;
        return $"c{n}";
    }

    /// <summary>The track's clips with <paramref name="clip"/> placed: others under it are cut back.</summary>
    public static List<MidiClip> Place(MidiTrack track, MidiClip clip, IEnumerable<MidiClip>? others = null)
    {
        var result = new List<MidiClip>();
        int next = 1;
        string Fresh()
        {
            string id;
            do id = $"c{next++}"; while ((track.Clips ?? []).Any(c => c.Id == id) || result.Any(c => c.Id == id) || id == clip.Id);
            return id;
        }
        foreach (var c in others ?? (track.Clips ?? []).Where(c => c.Id != clip.Id))
            foreach (var part in MidiTracks.Carve(c, clip.Start, clip.Start + clip.Length))
                result.Add(result.Any(r => r.Id == part.Id) || part.Id == clip.Id ? part with { Id = Fresh() } : part);
        result.Add(clip);
        return result;
    }

    /// <summary>Splits a clip at song time <paramref name="at"/> into two that play as before.</summary>
    public static List<MidiClip> Split(MidiTrack track, MidiClip clip, double at)
    {
        if (at <= clip.Start + 0.005 || at >= clip.Start + clip.Length - 0.005) return [.. track.Clips ?? []];
        var right = MidiTracks.Shift(clip, at - clip.Start) with { Id = NewId(track), Start = at, Length = clip.Start + clip.Length - at };
        return (track.Clips ?? []).SelectMany(c => c.Id == clip.Id ? new[] { clip with { Length = at - clip.Start }, right } : [c]).ToList();
    }

    /// <summary>The notes a clip plays in song time, with which loop pass each is (0: the first).</summary>
    public static IEnumerable<(MidiNote Note, int Pass)> Played(MidiClip c)
    {
        double span = c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length;
        var notes = c.Notes.Where(n => n.Time >= 0 && n.Time < span).ToList();
        for (int pass = 0; ; pass++)
        {
            double offset = pass * (c.Loop > 0 ? c.Loop : 0);
            if (offset >= c.Length - 1e-9 || (pass > 0 && c.Loop <= 0)) yield break;
            foreach (var n in notes)
            {
                double at = offset + n.Time;
                if (at < c.Length - 1e-6) yield return (n with { Time = c.Start + at, Length = Math.Max(0.01, Math.Min(n.Length, c.Length - at)) }, pass);
            }
        }
    }
}
