using System.Globalization;
using System.Text.Json;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>Whether the project's timing is still the map's.</summary>
public enum TimingState
{
    /// <summary>The same red lines, or a project that follows no difficulty.</summary>
    Same,
    /// <summary>The difficulty has other red lines now.</summary>
    Changed,
    /// <summary>The difficulty is gone or renamed, and others of its song are there to follow.</summary>
    Gone,
}

/// <param name="Next">The map's timing with the project's audio offset (Changed).</param>
/// <param name="What">What changed, in words (Changed), or the difficulty that is gone.</param>
/// <param name="Candidates">The difficulties to choose from (Gone), one with the project's own red lines first.</param>
public sealed record TimingCheck(TimingState State, TimingMap? Next = null, string What = "", IReadOnlyList<OsuTimingCandidate>? Candidates = null);

/// <summary>A hit to look at after a timing update: its lane and where it is now.</summary>
public sealed record HitToCheck(string Lane, double Time);

/// <summary>What a new timing does to a project, worked out before anything is changed.</summary>
public sealed record TimingPlan(TimingMap Next, BeatMatch Match, SongCorrections Corrections, List<SectionEntry>? Sections, List<MidiTrack> Tracks, AutomationFile Automation)
{
    public int Hits { get; init; }
    public int Notes { get; init; }
    public int Clips { get; init; }
    public int Points { get; init; }
    public int SectionsMoved { get; init; }
    /// <summary>The largest move of a hit, note, clip or point, in milliseconds.</summary>
    public double LargestMs { get; init; }
    /// <summary>Hits whose beat had no clear match, or that the new grid puts somewhere else than their place in the beat.</summary>
    public IReadOnlyList<HitToCheck> ToCheck { get; init; } = [];
    /// <summary>MIDI clips that repeat a loop over a tempo that is not the same all through (names).</summary>
    public IReadOnlyList<string> LoopsToCheck { get; init; } = [];
    /// <summary>Frozen tracks whose audio no longer fits what they hold (names): they play live again.</summary>
    public IReadOnlyList<string> Unfrozen { get; init; } = [];

    public bool Moves => Hits + Notes + Clips + Points + SectionsMoved > 0;

    /// <summary>"412 hits, 36 notes and 12 automation points move", or "nothing moves".</summary>
    public string Moving
    {
        get
        {
            var parts = new List<string>();
            void Part(int n, string one) { if (n > 0) parts.Add($"{n} {one}{(n == 1 ? "" : "s")}"); }
            Part(Hits, "hit"); Part(Notes, "MIDI note");
            if (Notes == 0) Part(Clips, "MIDI clip");
            Part(Points, "automation point");
            if (parts.Count == 0) Part(SectionsMoved, "section");
            if (parts.Count == 0) return "nothing moves";
            bool one = parts.Count == 1 && parts[0].StartsWith("1 ", StringComparison.Ordinal);
            return (parts.Count == 1 ? parts[0] : $"{string.Join(", ", parts.SkipLast(1))} and {parts[^1]}") + (one ? " moves" : " move");
        }
    }
}

/// <summary>
/// The project follows the timing of its map. The difficulty its timing came from is compared with the project's red lines;
/// where they differ, the new ones are taken with everything that stores a time moved along (<see cref="BeatMatch"/>):
/// drum hits, MIDI clips and notes, automation of lanes and devices, and the sections' bars. The song, the stems, a sample's
/// start and end and the audio offset stay. Before anything is written the project is backed up, and the backup read back.
/// </summary>
public static class TimingUpdate
{
    private const double SameMs = 1e-6;
    /// <summary>A shorter move is not one (0.1 ms).</summary>
    private const double Moved = 0.0001;

    /// <summary>The same red lines (the audio offset is the project's own and does not count).</summary>
    public static bool SameLines(IReadOnlyList<RedLine> a, IReadOnlyList<RedLine> b) =>
        a.Count == b.Count && a.Zip(b).All(x => Math.Abs(x.First.OffsetMs - x.Second.OffsetMs) <= SameMs
            && Math.Abs(x.First.MsPerBeat - x.Second.MsPerBeat) <= SameMs && x.First.Meter == x.Second.Meter);

    /// <summary>The difficulties the project's timing can come from: the song's own mapset, else the one picked in Export.</summary>
    public static IReadOnlyList<OsuTimingCandidate> Candidates(ProjectSession p)
    {
        try
        {
            var own = p.OsuTimingCandidates();
            if (own.Count > 0) return own;
            return OsuEndpoints.SettingsOf(p).MapsetFolder is { } folder && Directory.Exists(folder) ? OsuTimingSource.In(folder) : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Reads the difficulty the timing came from and compares. One that cannot be read right now (osu! is saving it) counts as the same.</summary>
    public static TimingCheck Check(ProjectSession p)
    {
        if (p.Timing is not { OsuFile: { } file } timing) return new(TimingState.Same);
        try
        {
            if (!File.Exists(file))
            {
                var others = Candidates(p).Where(c => !string.Equals(c.Path, file, StringComparison.OrdinalIgnoreCase)).ToList();
                if (others.Count == 0) return new(TimingState.Same);
                return new(TimingState.Gone, What: Path.GetFileNameWithoutExtension(file),
                    Candidates: [.. others.OrderByDescending(c => SameLines(OsuTimingSource.Lift(c.Path).RedLines, timing.RedLines))]);
            }
            var map = OsuTimingSource.Lift(file, timing.AudioOffsetMs);
            if (map.RedLines.Count == 0 || SameLines(map.RedLines, timing.RedLines)) return new(TimingState.Same);
            return new(TimingState.Changed, map, Difference(timing.RedLines, map.RedLines));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(TimingState.Same); }
    }

    /// <summary>What a project takes from a difficulty: its red lines, with the project's own audio offset (estimated only for a project that had no timing).</summary>
    public static TimingMap From(ProjectSession p, string osuFile)
    {
        if (p.Timing is { } now) return Usable(OsuTimingSource.Lift(osuFile, now.AudioOffsetMs));
        return p.Estimated(Usable(OsuTimingSource.Lift(osuFile)));
    }

    private static TimingMap Usable(TimingMap map) => map.RedLines.Count > 0 ? map : throw new InvalidOperationException("That difficulty has no red line.");

    /// <summary>What differs between two sets of red lines: "offset +6 ms", "180 to 180.05 BPM", "3 red lines instead of 1".</summary>
    public static string Difference(IReadOnlyList<RedLine> was, IReadOnlyList<RedLine> now)
    {
        static string N(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
        if (was.Count != now.Count) return $"{now.Count} red line{(now.Count == 1 ? "" : "s")} instead of {was.Count}";
        var parts = new List<string>();
        var offsets = was.Zip(now, (a, b) => b.OffsetMs - a.OffsetMs).ToList();
        var moved = offsets.Where(o => Math.Abs(o) > SameMs).ToList();
        if (moved.Count > 0)
        {
            bool all = moved.Count == offsets.Count && moved.All(o => Math.Abs(o - moved[0]) < 0.001);
            double largest = moved.MaxBy(Math.Abs);
            string by = $"{(largest > 0 ? "+" : "")}{N(largest, "0.###")} ms";
            parts.Add(all ? $"offset {by}" : $"{moved.Count} of {was.Count} red lines moved, by up to {by}");
        }
        var tempos = was.Zip(now).Where(x => Math.Abs(x.First.MsPerBeat - x.Second.MsPerBeat) > SameMs).ToList();
        if (tempos.Count > 0)
        {
            var (a, b) = tempos[0];
            string from = N(a.Bpm, "0.###"), to = N(b.Bpm, "0.###");
            if (from == to) (from, to) = (N(a.Bpm, "0.######"), N(b.Bpm, "0.######"));
            parts.Add($"{from} to {to} BPM{(tempos.Count > 1 ? $" and {tempos.Count - 1} more tempo change{(tempos.Count == 2 ? "" : "s")}" : "")}");
        }
        int meters = was.Zip(now).Count(x => x.First.Meter != x.Second.Meter);
        if (meters > 0) parts.Add(meters == 1 ? "another time signature" : $"{meters} other time signatures");
        return parts.Count == 0 ? "the same red lines" : string.Join(", ", parts);
    }

    /// <summary>Works out what a new timing moves; changes nothing.</summary>
    public static TimingPlan Plan(ProjectSession p, TimingMap next)
    {
        BeatGrid old = p.Grid, grid = next.ToBeatGrid(p.Mix.DurationSeconds);
        var match = new BeatMatch(old, grid);
        double largest = 0;
        bool Counts(double from, double to)
        {
            double by = Math.Abs(to - from);
            if (by <= Moved) return false;
            largest = Math.Max(largest, by);
            return true;
        }

        // Drum hits: from where each is heard (its snapped time) to the same place in the new beat.
        var heard = new Dictionary<(string, double), double>();
        foreach (var h in p.Hits) if (h.Instrument is { } lane) heard[(lane.ToLowerInvariant(), h.Time)] = h.OutputTime;
        var corrections = new SongCorrections();
        var placed = new List<(DrumHit Hit, bool Clear)>();
        int hits = 0;
        foreach (var (lane, own) in p.Refine.Corrections)
        {
            var list = new List<PlacedHit>();
            foreach (var h in own.Hits)
            {
                bool plays = heard.TryGetValue((lane.ToLowerInvariant(), h.Time), out double at);
                if (!plays) at = h.Time;
                double to = match.Move(at);
                list.Add(match.Same ? h : h with { Time = to });
                if (!plays) continue;
                if (Counts(at, to)) hits++;
                placed.Add((new DrumHit(default, to, h.Velocity, 1) { Instrument = lane }, match.IsClear(at)));
            }
            corrections[lane] = new LaneCorrections { Hits = list, Add = own.Add, Reject = own.Reject, Confirm = own.Confirm };
        }
        var check = new List<HitToCheck>();
        if (!match.Same)
        {
            // Snapped as the project will: a hit the new grid pulls elsewhere is one to look at.
            var lands = GridQuantizer.Snap([.. placed.Select(x => x.Hit).OrderBy(h => h.Time)], grid)
                .GroupBy(h => (h.Instrument, h.Time)).ToDictionary(g => g.Key, g => g.First().OutputTime);
            foreach (var (hit, clear) in placed)
            {
                double at = lands[(hit.Instrument, hit.Time)];
                if (!clear || Math.Abs(at - hit.Time) > 0.001) check.Add(new(hit.Instrument!, at));
            }
        }

        // Automation: every curve's points, of lanes and of devices.
        var automation = AutomationEndpoints.Read(p).Copy();
        var movedCurves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int points = 0;
        List<AutomationPoint> Along(string lane, IReadOnlyList<AutomationPoint> from) => [.. from.Select(a =>
        {
            double to = Math.Max(0, match.Move(a.Time));
            if (Counts(a.Time, to)) { points++; movedCurves.Add(lane); }
            return a with { Time = to };
        })];
        foreach (var (lane, curves) in automation.Lanes)
            foreach (var key in curves.Keys.ToList()) curves[key] = curves[key] with { Points = Along(lane, curves[key].Points) };
        foreach (var (lane, curves) in automation.Devices)
            foreach (var key in curves.Keys.ToList()) curves[key] = curves[key] with { Points = Along(lane, curves[key].Points) };

        // MIDI clips: both ends, the loop, and the notes, which are kept from the clip's start.
        int clips = 0, notes = 0;
        var loops = new List<string>();
        var unfrozen = new List<string>();
        MidiClip Clip(MidiTrack track, MidiClip c)
        {
            double start = Math.Max(0, match.Move(c.Start)), end = match.Move(c.Start + c.Length);
            if (Counts(c.Start, start) | Counts(c.Start + c.Length, end)) clips++;
            double From(double inside) => match.Move(c.Start + inside) - start;
            var list = new List<MidiNote>();
            foreach (var n in c.Notes)
            {
                double at = From(n.Time);
                if (Counts(c.Start + n.Time, start + at)) notes++;
                list.Add(n with { Time = at, Length = Math.Max(0.01, From(n.Time + n.Length) - at) });
            }
            double loop = c.Loop > 0 ? Math.Max(0.02, From(c.Loop)) : 0;
            if (c.Loop > 0)
                for (int pass = 1; pass * c.Loop < c.Length; pass++)
                    if (Math.Abs(From(pass * c.Loop) - pass * loop) > 0.005) { loops.Add(c.Name is { Length: > 0 } name ? $"{track.Name}: {name}" : track.Name); break; }
            return c with { Start = start, Length = Math.Max(0.01, end - start), Loop = loop, Notes = list };
        }
        var tracks = MidiTracks.Load(p).Tracks.Select(t =>
        {
            if (match.Same) return t;
            int before = clips + notes;
            var now = t with { Clips = [.. (t.Clips ?? []).Select(c => Clip(t, c))] };
            if (!t.Frozen || clips + notes == before && !movedCurves.Contains(t.Lane)) return now;
            unfrozen.Add(t.Name);
            return now with { Frozen = false };
        }).ToList();

        var sections = Sections(p.Refine.Sections, old, grid, match, out int sectionsMoved);
        return new TimingPlan(next, match, corrections, sections, tracks, automation)
        {
            Hits = hits, Notes = notes, Clips = clips, Points = points, SectionsMoved = sectionsMoved, LargestMs = largest * 1000,
            ToCheck = [.. check.DistinctBy(c => (c.Lane, Math.Round(c.Time, 4))).OrderBy(c => c.Time)], LoopsToCheck = [.. loops.Distinct()], Unfrozen = unfrozen,
        };
    }

    /// <summary>
    /// Sections are whole bars: each cut goes to the bar line closest to where it is in the song. They still cover every bar once,
    /// and each keeps at least one.
    /// </summary>
    internal static List<SectionEntry>? Sections(List<SectionEntry>? sections, BeatGrid old, BeatGrid next, BeatMatch match, out int moved)
    {
        moved = 0;
        if (sections is not { Count: > 0 } || match.Same) return sections;
        int Bar(int barsBefore) => (int)Math.Round(next.BeatPosition(match.Move(old.TimeAt(barsBefore * old.BeatsPerBar))) / next.BeatsPerBar);
        var result = new List<SectionEntry>();
        int from = 0;
        foreach (var s in sections)
        {
            int to = Math.Max(from + 1, Bar(s.LastBar));
            if (from > 0 && Math.Abs(next.TimeAt(from * next.BeatsPerBar) - old.TimeAt((s.FirstBar - 1) * old.BeatsPerBar)) > Moved) moved++;
            result.Add(new SectionEntry { Name = s.Name, FirstBar = from + 1, LastBar = to });
            from = to;
        }
        return result;
    }

    /// <summary>
    /// Takes the new timing: a backup that was read back first, then the project's files; when a file cannot be written the ones
    /// before it are put back. Returns the plan carried out and the backup's folder (null: the timing already was this one).
    /// </summary>
    public static (TimingPlan Plan, string? Backup) Apply(ProjectSession p, TimingMap next)
    {
        if (p.Timing is { } now && SameLines(now.RedLines, next.RedLines) && now.AudioOffsetMs == next.AudioOffsetMs)
        {
            // Only which difficulty it follows: nothing moves.
            if (now.OsuFile != next.OsuFile || now.Source != next.Source) p.Follow(next with { RedLines = now.RedLines });
            return (Plan(p, p.Timing!), null);
        }
        var plan = Plan(p, next);
        string backup = Backup(p.OutDir);
        p.Retime(plan);
        return (plan, backup);
    }

    /// <summary>
    /// Copies the project's files into backups\timing-&lt;time&gt;, a project folder of its own that Open folder opens, and reads the copy
    /// back: every file byte for byte, and those the update changes as the app reads them (one that is damaged already is not written over). Throws when any of it fails.
    /// </summary>
    public static string Backup(string projectFolder, DateTime? now = null)
    {
        string? folder = null;
        try
        {
            folder = ProjectFormat.Backup(projectFolder, $"timing-{now ?? DateTime.Now:yyyyMMdd-HHmmss}")
                     ?? throw new InvalidOperationException("The project has no files to back up.");
            Verify(projectFolder, folder);
            return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            throw new InvalidOperationException($"The timing was not changed: the project could not be backed up first ({e.Message.TrimEnd('.')}).", e);
        }
    }

    internal static void Verify(string projectFolder, string backup)
    {
        foreach (string file in ProjectFormat.BackedUp(projectFolder))
        {
            string copy = Path.Combine(backup, Path.GetRelativePath(projectFolder, file));
            if (!File.Exists(copy) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(copy)))
                throw new InvalidDataException($"{Path.GetFileName(file)} was not copied whole");
        }
        ProjectFormat.RequireReadable(RefineFile.Load(Path.Combine(backup, RefineFile.DefaultName)));
        AutomationFile.Load(Path.Combine(backup, AutomationFile.DefaultName));
        // A damaged midi.json reads as no tracks at all: writing that back would lose them.
        string midi = Path.Combine(backup, MidiTracks.FileName);
        if (File.Exists(midi)) using (JsonDocument.Parse(File.ReadAllText(midi))) { }
    }
}
