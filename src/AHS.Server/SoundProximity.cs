using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Core.Sounds;

namespace HSAssist.Server;

/// <summary>
/// Sound proximity (restored from before the cleanup, where the picker opened on "closest sound
/// first"): the library's one-shots ranked by how close each sounds to a basic kit lane's typical
/// hit. The lane's hit is heard in its own kit stem (kick, snare, hats, toms, ride, crash) at its
/// own hits, or, with fewer than 4, at the stem's own attacks; the most typical of up to 150 is
/// the target. Library descriptions are made once and cached (out/app/sample_shapes.json).
/// </summary>
public static class SoundProximity
{
    /// <summary>One-shots are up to 1 s; crashes, rides and open hats ring longer, so theirs may be up to 4 s.</summary>
    private const double OneShotMaxSeconds = 1.0, CymbalMaxSeconds = 4.0;
    private static readonly HashSet<string> Cymbals = new(StringComparer.OrdinalIgnoreCase) { "crash", "ride", "openhat" };
    private static readonly string[] DrumTags = ["kick", "snare", "clap", "hat", "openhat", "tom", "crash", "ride", "perc"];
    private static readonly object Gate = new();
    private static List<SampleShape>? _library;
    /// <summary>The library that is described: with other sample folders it is another one.</summary>
    private static SampleLibrary? _of;
    private static readonly Dictionary<string, List<SampleShape>> CandidatesByType = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProjectSession, Dictionary<string, (string Key, float[]? Shape)>> Targets = new();

    /// <summary>The basic kit lanes this works on (a "perc" lane has no kit stem of its own).</summary>
    public static bool Applies(ProjectSession p, string lane) =>
        p.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase)) is { } e && e.Type != "perc" && StemMap.StemOf(p, e.Type) is not null;

    /// <summary>The library's one-shots described (the first time: read from the cache, describing only what is new).</summary>
    public static IReadOnlyList<SampleShape> Library(AppState s)
    {
        lock (Gate)
        {
            Of(s.Library);
            return _library ??= SampleShapes.Index(s.Library.Entries.Select(e => e.Path), maxSeconds: CymbalMaxSeconds,
                                                   cachePath: Path.Combine(s.OutputRoot, "sample_shapes.json"));
        }
    }

    private static void Of(SampleLibrary library)
    {
        if (ReferenceEquals(_of, library)) return;
        (_of, _library) = (library, null);
        CandidatesByType.Clear();
    }

    /// <summary>One-shots for a lane type: those tagged for it, else any drum one-shot, else all; no loops.</summary>
    private static List<SampleShape> Candidates(AppState s, string type)
    {
        lock (Gate)
        {
            Of(s.Library);
            if (CandidatesByType.TryGetValue(type, out var cached)) return cached;
            double maxSeconds = Cymbals.Contains(type) ? CymbalMaxSeconds : OneShotMaxSeconds;
            var shapes = Library(s).Where(x => x.Seconds <= maxSeconds).ToList();
            var tags = s.Library.Entries.ToDictionary(e => e.Path, e => e.Tags, StringComparer.OrdinalIgnoreCase);
            List<SampleShape> With(IEnumerable<string> wanted)
            {
                var set = wanted.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return shapes.Where(x => tags.TryGetValue(x.Path, out var t) && !t.Contains("loop") && t.Any(set.Contains)).ToList();
            }
            var forType = With([type]);
            return CandidatesByType[type] = forType.Count > 0 ? forType : With(DrumTags) is { Count: > 0 } drums ? drums : shapes;
        }
    }

    /// <summary>The lane's typical hit, described from its kit stem (kept while its hits stay the same).</summary>
    private static float[]? Target(ProjectSession p, string lane)
    {
        var entry = p.Lanes.First(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase));
        if (StemMap.StemOf(p, entry.Type) is not { } stemName || stemName == "drums") return null;
        var own = p.Hits.Where(h => !h.Silent && string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase)).Select(h => h.OutputTime).ToList();
        string key = $"{stemName}|{own.Count}|{own.Sum():F3}";
        var cache = Targets.GetOrCreateValue(p);
        lock (cache) if (cache.TryGetValue(lane, out var known) && known.Key == key) return known.Shape;
        var stem = p.Kit[stemName];
        var times = own.Count >= 4 ? own
            : OnsetDetector.Detect(stem.ToMono(), stem.SampleRate).OrderByDescending(o => o.PeakDb).Take(150).Select(o => o.Time).ToList();
        if (times.Count > 150) times = Enumerable.Range(0, 150).Select(i => times[(int)((long)i * times.Count / 150)]).ToList();
        var mel = MelFeatures.Compute(stem);
        var target = ClipExtractor.Medoid(times.Select(t => ClipExtractor.Shape(mel, t)).ToList());
        lock (cache) cache[lane] = (key, target);
        return target;
    }

    /// <summary>The library one-shots closest in sound to a basic kit lane's typical hit (empty when it does not apply).</summary>
    public static List<(SampleShape Sample, float Distance)> Rank(AppState s, ProjectSession p, string lane, int count = 200)
    {
        if (!Applies(p, lane) || Target(p, lane) is not { } target) return [];
        string type = p.Lanes.First(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase)).Type;
        return SampleShapes.Rank(target, Candidates(s, type), count);
    }
}
