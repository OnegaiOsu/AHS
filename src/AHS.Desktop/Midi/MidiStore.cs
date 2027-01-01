using AHS.Desktop.Timeline;
using AHS.Server;

namespace AHS.Desktop.Midi;

/// <summary>A clip that was copied: the track it is from (or is to go to), and the automation under it.</summary>
public sealed record CopiedClip(string Track, MidiClip Clip, AutomationCopy Automation);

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
    /// <summary>The clip open in the piano roll, by its track and id; another clip clicked opens that one. Set, it is the only one selected.</summary>
    public (string Track, string Clip)? Selected { get => _selected; set => Pick([], value); }
    private (string Track, string Clip)? _selected;
    /// <summary>Another clip is open.</summary>
    public event Action? SelectionChanged;

    private readonly HashSet<(string Track, string Clip)> _picked = [];
    /// <summary>The clips selected together (Ctrl or Shift+click), the open one among them; with none picked, that one.</summary>
    public IReadOnlyList<(string Track, string Clip)> SelectedClips =>
        [.. (_picked.Count > 0 ? _picked : _selected is { } one ? [one] : Enumerable.Empty<(string Track, string Clip)>()).Where(c => Clip(c.Track, c.Clip) is not null)];
    public bool IsSelected(string track, string clip) => _picked.Contains((track, clip)) || _selected == (track, clip);

    /// <summary>Other clips are selected, or the selected ones are dragged elsewhere.</summary>
    public event Action? PicksChanged;

    /// <summary>While the selected clips are dragged: how far (seconds), and whether copies are (Ctrl).</summary>
    public (double By, bool Copy)? Dragging
    {
        get => _dragging;
        set { if (_dragging == value) return; _dragging = value; PicksChanged?.Invoke(); }
    }
    private (double By, bool Copy)? _dragging;

    /// <summary>These clips selected, one of them open.</summary>
    public void Pick(IEnumerable<(string Track, string Clip)> clips, (string Track, string Clip)? open)
    {
        var picks = clips.ToHashSet();
        if (picks.Count < 2) picks.Clear();
        bool other = _selected != open;
        if (!other && _picked.SetEquals(picks)) return;
        _picked.Clear();
        _picked.UnionWith(picks);
        _selected = open;
        if (other) SelectionChanged?.Invoke();
        PicksChanged?.Invoke();
    }

    /// <summary>Only the open clip stays selected.</summary>
    public void PickOne() => Pick([], _selected);

    /// <summary>Ctrl+click on a clip: it joins the selection, or leaves it.</summary>
    public void PickAlso(string track, string clip)
    {
        var picks = SelectedClips.ToList();
        if (!picks.Remove((track, clip))) { picks.Add((track, clip)); Pick(picks, (track, clip)); }
        else Pick(picks, _selected is { } open && picks.Contains(open) ? open : picks.Count > 0 ? picks[0] : null);
    }

    /// <summary>Shift+click on a clip: every clip from the open one to this, in time and over the tracks between, in the order they are shown.</summary>
    public void PickTo(string track, string clip)
    {
        if (Selected is not { } open || SelectedClip is not { } from || Clip(track, clip) is not { } to) { Selected = (track, clip); return; }
        double start = Math.Min(from.Start, to.Start), end = Math.Max(from.Start + from.Length, to.Start + to.Length);
        var order = studio.TrackOrder().Select(TrackOf).OfType<string>().ToList();
        int a = order.IndexOf(open.Track), b = order.IndexOf(track);
        Pick(order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1)
            .SelectMany(t => (Track(t)?.Clips ?? []).Where(c => c.Start < end - 0.0005 && c.Start + c.Length > start + 0.0005).Select(c => (t, c.Id))), open);      // the first click stays the start
    }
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
        PickThere();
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

    public void SetClip(string track, MidiClip clip, bool save = true)
    {
        // Notes moved or pasted in the piano roll, to the clip's start too.
        if (clip.Notes.Any(n => MidiTracks.OnStart(n.Time) != n.Time)) clip = clip with { Notes = [.. clip.Notes.Select(n => n with { Time = MidiTracks.OnStart(n.Time) })] };
        SetClips(track, [.. (Track(track)?.Clips ?? []).Select(c => c.Id == clip.Id ? clip : c)], save);
    }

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

    // ---- The selected clips --------------------------------------------------------------------------

    /// <summary>The selected clips, the earliest first, each with its track's automation under it: volume, pan, pitch and every device's curves.</summary>
    public List<CopiedClip> CopyClips()
    {
        if (_project is not { } p) return [];
        var (file, chains) = (AutomationEndpoints.Read(p), Chains.Read(p));
        return [.. SelectedClips.Select(s => (s.Track, Clip: Clip(s.Track, s.Clip)!)).OrderBy(c => c.Clip.Start)
            .Select(c => new CopiedClip(c.Track, c.Clip, AutomationCopy.Range(p.OutDir, file, chains.Of(LaneOf(c.Track)), LaneOf(c.Track), c.Clip.Start, c.Clip.Start + c.Clip.Length)))];
    }

    /// <summary>
    /// Copied clips (see <see cref="CopyClips"/>) onto their tracks, the first of them at <paramref name="at"/>, and selected there. Their
    /// automation takes the place of what the tracks have under them; before and after, the tracks' curves stay as they are. One undo
    /// step. Returns how many curves went along.
    /// </summary>
    /// <param name="move">They are the clips that are there, somewhere else: they and their automation leave the old place.</param>
    public PasteResult PutClips(IReadOnlyList<CopiedClip> copied, double at, bool move = false)
    {
        if (_project is not { } p || copied.Count == 0) return PasteResult.Nothing;
        double first = copied.Min(c => c.Clip.Start);
        var put = copied.Select(c => c with { Clip = c.Clip with { Start = at + (c.Clip.Start - first) } }).ToList();
        if (!move) put = [.. put.GroupBy(c => c.Track).SelectMany(on =>
            on.Zip(MidiTracks.WithNewIds(on.Select(c => c.Clip), Track(on.Key)?.Clips ?? []), (c, own) => c with { Clip = own }))];
        int open = move && Selected is { } s ? put.FindIndex(c => (c.Track, c.Clip.Id) == s) : 0;
        var done = PasteResult.Nothing;
        studio.History.Join(() =>
        {
            Tracks = [.. Tracks.Select(t => put.Where(c => c.Track == t.Id).Select(c => c.Clip).ToList() is { Count: > 0 } on
                ? t with { Clips = [.. MidiTracks.Place([.. (t.Clips ?? []).Where(c => on.All(x => x.Id != c.Id))], on).OrderBy(c => c.Start)] } : t)];
            Write();
            AutomationEndpoints.Change(p, file => (move ? TakeOut(file, copied, put) : 0) + (done = Paste(p, file, put)).Curves > 0);
        });
        var picks = put.Select(c => (c.Track, c.Clip.Id)).ToList();
        Pick(picks, picks[Math.Max(0, open)]);
        if (done.Curves > 0) studio.Changed();
        return done;
    }

    /// <summary>The clips' automation put where they are now. A curve that several of them bring counts once.</summary>
    private PasteResult Paste(ProjectSession p, AHS.Core.Automation.AutomationFile file, IReadOnlyList<CopiedClip> clips)
    {
        var chains = Chains.Read(p);
        var all = PasteResult.Nothing;
        foreach (var on in clips.GroupBy(c => LaneOf(c.Track)))
        {
            var each = on.Select(c => c.Automation.PasteAt(file, p.OutDir, on.Key, chains.Of(on.Key), c.Clip.Start, key => studio.StandsAt(on.Key, key))).ToList();
            all = all.And(new PasteResult(each.Max(r => r.Curves), [.. each.SelectMany(r => r.LeftOut).Distinct()]));
        }
        return all;
    }

    /// <summary>The automation of clips taken out where they were; how many curves that changed.</summary>
    private static int TakeOut(AHS.Core.Automation.AutomationFile file, IEnumerable<CopiedClip> clips, IReadOnlyList<CopiedClip> moved)
    {
        static (double, double) Times(CopiedClip c) => (c.Clip.Start, c.Clip.Start + c.Clip.Length);
        return clips.GroupBy(c => c.Track).Sum(on => AutomationCopy.TakeOut(file, LaneOf(on.Key), on.Select(Times), [.. moved.Where(c => c.Track == on.Key).Select(Times)]));
    }

    /// <summary>The selected clips once more, right after themselves: the first copy begins where the last clip ends.</summary>
    public PasteResult DuplicateClips() =>
        CopyClips() is { Count: > 0 } clips ? PutClips(clips, clips.Max(c => c.Clip.Start + c.Clip.Length)) : PasteResult.Nothing;

    /// <summary>The selected clips deleted, as one undo step; their automation stays.</summary>
    public void DeleteClips() => Remove(SelectedClips);

    /// <summary>The selected clips and the automation under them taken out, as one undo step: how many curves that changed.</summary>
    public (List<CopiedClip> Clips, int Curves) CutClips()
    {
        var cut = CopyClips();
        int curves = 0;
        if (_project is { } p && cut.Count > 0) studio.History.Join(() =>
        {
            Remove(SelectedClips);
            AutomationEndpoints.Change(p, file => (curves = TakeOut(file, cut, [])) > 0);
        });
        if (curves > 0) studio.Changed();
        return (cut, curves);
    }

    // ---- A time range over some tracks --------------------------------------------------------------

    /// <summary>
    /// What clips are from one time to another: a clip that goes on outside is cut there, as a split does it. The shortest a clip can be
    /// (10 ms) is the least that is cut off: one lined up with the song by a few milliseconds is in the range as a whole, or not at all.
    /// </summary>
    internal static List<MidiClip> Inside(IEnumerable<MidiClip> clips, Span range) =>
        [.. clips.Select(c => (Clip: c, Part: PartIn(c, range))).Where(x => x.Part is not null).Select(x => Between(x.Clip, x.Part!.Value.Start, x.Part.Value.End))];

    /// <summary>What is left of clips with a time range taken out (see <see cref="Inside"/>). What is left is still that clip, with its id; a second part gets one of its own.</summary>
    /// <param name="known">Clips whose ids the second parts do not take either.</param>
    internal static List<MidiClip> Outside(IReadOnlyList<MidiClip> clips, Span range, IReadOnlyList<MidiClip>? known = null)
    {
        var left = new List<MidiClip>();
        foreach (var c in clips)
        {
            if (PartIn(c, range) is not { } part) { left.Add(c); continue; }
            double end = c.Start + c.Length;
            if (part.Start > c.Start) left.Add(Between(c, c.Start, part.Start));
            if (part.End >= end) continue;
            var after = Between(c, part.End, end);
            left.Add(part.Start > c.Start ? MidiTracks.WithNewIds([after], clips.Concat(left).Concat(known ?? []))[0] : after);
        }
        return left;
    }

    private const double Shortest = 0.01;

    private static Span? PartIn(MidiClip c, Span range)
    {
        double end = c.Start + c.Length;
        if (c.Length < 2 * Shortest) return range.Contains(c.Start + 0.0005) ? new(c.Start, end) : null;
        if (Math.Min(end, range.End) - Math.Max(c.Start, range.Start) < Shortest) return null;
        return new(c.Start > range.Start - Shortest ? c.Start : range.Start, end < range.End + Shortest ? end : range.End);
    }

    private static MidiClip Between(MidiClip c, double start, double end) =>
        start == c.Start ? end == c.Start + c.Length ? c : c with { Length = end - start } : MidiTracks.Shift(c, start - c.Start) with { Start = start, Length = end - start };

    /// <summary>The clips of these tracks in a time range, in song time.</summary>
    public List<(string Track, MidiClip Clip)> ClipsIn(IEnumerable<string> tracks, Span range) =>
        [.. tracks.SelectMany(t => Inside(Track(t)?.Clips ?? [], range).Select(c => (t, c)))];

    /// <summary>
    /// These tracks without what they have in the time ranges, and with <paramref name="put"/> on them. A clip keeps its id where no other
    /// has it. What would be before the song's start is cut off. No undo step of its own: see <see cref="ProjectHistory.Join"/>.
    /// </summary>
    public void PutRange(IReadOnlyCollection<string> tracks, IReadOnlyList<Span> cleared, IReadOnlyList<(string Track, MidiClip Clip)> put)
    {
        bool changed = false;
        var now = Tracks.Select(t =>
        {
            if (!tracks.Contains(t.Id)) return t;
            List<MidiClip> was = t.Clips ?? [], clips = was;
            foreach (var range in cleared) clips = Outside(clips, range, was);
            var on = new List<MidiClip>();
            foreach (var clip in put.Where(c => c.Track == t.Id).Select(c => c.Clip))
            {
                double end = clip.Start + clip.Length;
                if (end < Shortest) continue;
                var own = clip.Start > -Shortest ? clip with { Start = Math.Max(0, clip.Start) } : Between(clip, 0, end);
                var others = clips.Concat(on).ToList();
                on.Add(others.Any(c => c.Id == own.Id) ? MidiTracks.WithNewIds([own], was.Concat(others))[0] : own);
            }
            if (on.Count > 0) clips = MidiTracks.Place(clips, on);
            if (clips.SequenceEqual(was)) return t;
            changed = true;
            return t with { Clips = [.. clips.OrderBy(c => c.Start)] };
        }).ToList();
        if (!changed) return;
        Tracks = now;
        PickThere();
        Write();
    }

    /// <summary>Of the selected clips, those that are still there.</summary>
    private void PickThere()
    {
        var there = SelectedClips;
        Pick(there, Selected is { } s && Clip(s.Track, s.Clip) is not null ? s : there.Count > 0 ? there[0] : null);
    }

    private void Remove(IReadOnlyCollection<(string Track, string Clip)> gone)
    {
        if (gone.Count == 0) return;
        Checkpoint();
        Tracks = [.. Tracks.Select(t => t with { Clips = [.. (t.Clips ?? []).Where(c => !gone.Contains((t.Id, c.Id)))] })];
        PickOne();
        Write();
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
    public static List<MidiClip> Place(MidiTrack track, MidiClip clip, IEnumerable<MidiClip>? others = null) =>
        MidiTracks.Place([.. others ?? (track.Clips ?? []).Where(c => c.Id != clip.Id)], clip);

    /// <summary>Splits a clip at song time <paramref name="at"/> into two that play as before.</summary>
    public static List<MidiClip> Split(MidiTrack track, MidiClip clip, double at)
    {
        if (at <= clip.Start + 0.005 || at >= clip.Start + clip.Length - 0.005) return [.. track.Clips ?? []];
        var right = MidiTracks.Shift(clip, at - clip.Start) with { Id = NewId(track), Start = at, Length = clip.Start + clip.Length - at };
        return (track.Clips ?? []).SelectMany(c => c.Id == clip.Id ? new[] { clip with { Length = at - clip.Start }, right } : [c]).ToList();
    }

    /// <summary>The notes a clip plays in song time, with which loop pass each is (0: the first).</summary>
    public static IEnumerable<(MidiNote Note, int Pass)> Played(MidiClip c) => Played(c, double.NegativeInfinity, double.PositiveInfinity);

    /// <summary>Of those, the ones that sound somewhere from one song time to another (or touch it): only these are made.</summary>
    public static IEnumerable<(MidiNote Note, int Pass)> Played(MidiClip c, double from, double to)
    {
        double span = Span(c);
        for (int pass = 0; Offset(c, pass) is { } offset && c.Start + offset <= to; pass++)
            foreach (var n in c.Notes)
            {
                double at = offset + n.Time;
                if (!(n.Time >= 0 && n.Time < span && at < c.Length - 1e-6) || c.Start + at > to) continue;
                double length = LengthAt(c, n, at);
                if (c.Start + at + length >= from) yield return (n with { Time = c.Start + at, Length = length }, pass);
            }
    }

    /// <summary>The pitches a clip sounds at a song time, each a bit. Asked many times a second: no note is made for it.</summary>
    public static UInt128 SoundingAt(MidiClip c, double time)
    {
        var pitches = UInt128.Zero;
        double span = Span(c);
        for (int pass = 0; Offset(c, pass) is { } offset && c.Start + offset <= time; pass++)
            foreach (var n in c.Notes)
            {
                double at = offset + n.Time;
                if (n.Time >= 0 && n.Time < span && at < c.Length - 1e-6 && time >= c.Start + at && time < c.Start + at + LengthAt(c, n, at)) pitches |= UInt128.One << n.Pitch;
            }
        return pitches;
    }

    /// <summary>What of a clip plays in one pass, where a pass begins (null: the clip has none so late), and how long a note that begins there sounds.</summary>
    private static double Span(MidiClip c) => c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length;
    private static double? Offset(MidiClip c, int pass)
    {
        double offset = pass * (c.Loop > 0 ? c.Loop : 0);
        return offset >= c.Length - 1e-9 || (pass > 0 && c.Loop <= 0) ? null : offset;
    }
    private static double LengthAt(MidiClip c, MidiNote n, double at) => Math.Max(0.01, Math.Min(n.Length, c.Length - at));
}
