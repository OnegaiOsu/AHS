using HSAssist.Core.Audio;
using Mapping_Tools.Core.BeatmapHelper;

namespace HSAssist.Osu;

/// <summary>
/// The sounds earlier exports put into sliders: hits on slider ticks, and before 0.2.1 on slider bodies too. Every export
/// gives the ticks their sounds and numbers anew, so the old ones go first: a line that stayed would play whatever has its number now.
/// </summary>
internal static class SliderSounds
{
    private const string Slide = "-sliderslide", Tick = "-slidertick";

    /// <summary>The first number of a tick's sound, as Mapping Tools has it.</summary>
    public const int FirstNumber = 100;

    /// <summary>How much quieter than the hit itself a tick plays it.</summary>
    public const double TickDb = -6;

    /// <summary>What a hit's file (its name tells the slot, and so how loud osu! plays it) is turned down to in a tick's.</summary>
    public static double TickLevel(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        bool Is(string sound) => name.Contains(sound, StringComparison.OrdinalIgnoreCase);
        var slot = Is("-hitwhistle") ? OsuHitsound.Whistle : Is("-hitfinish") ? OsuHitsound.Finish : Is("-hitclap") ? OsuHitsound.Clap : OsuHitsound.Normal;
        return Math.Round(slot.Level() / OsuVolume.Tick * Math.Pow(10, TickDb / 20), 4);
    }

    /// <summary>The files in a mapset, by name: with a sound in them, made there by the app and not changed since.</summary>
    public static HashSet<string> Old(ExportLedger ledger, string mapset)
    {
        bool Unchanged(string name)
        {
            string path = Path.Combine(mapset, name);
            if (!File.Exists(path) || SilentSlides.Is(path)) return false;
            // Backups from before hashes were kept only say that the app made it.
            return ledger.Known.TryGetValue(name, out string? hash) ? ExportLedger.HashOf(path) == hash : SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(name)) >= FirstNumber;
        }
        return ledger.Made.Where(n => IsOne(n) && Unchanged(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsOne(string name) => name.Contains(Slide, StringComparison.OrdinalIgnoreCase) || name.Contains(Tick, StringComparison.OrdinalIgnoreCase);

    /// <summary>The ones that only these difficulties play, which get theirs anew. What the rest of the mapset plays stays.</summary>
    public static HashSet<string> Unused(IReadOnlySet<string> old, string mapset, IEnumerable<string> difficulties)
    {
        if (old.Count == 0) return [];
        var rest = SampleUse.Of(mapset, difficulties.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(d => d, _ => (string?)null, StringComparer.OrdinalIgnoreCase));
        return old.Where(n => !rest.Uses(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The first number for new ticks: over the hitsounds' own, as the ticks of a slider whose hit has one of them look for a
    /// sound under it, and over the tick sounds in the mapset that stay.
    /// </summary>
    public static int FirstFree(string mapset, int highestHit, IReadOnlySet<string> gone)
    {
        var stay = Directory.EnumerateFiles(mapset).Select(f => Path.GetFileName(f)).Where(n => n.Contains(Tick, StringComparison.OrdinalIgnoreCase) && !gone.Contains(n));
        return Math.Max(FirstNumber, 1 + stay.Select(n => SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(n))).Append(highestHit).Max());
    }

    /// <summary>Takes the lines that play the files out of a difficulty's sliders. Its hits, repeats and slider ends play what they did.</summary>
    public static void TakeOut(Beatmap map, IReadOnlySet<string> files)
    {
        var names = files.Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var timing = map.BeatmapTiming;
        string own = SilentSlides.SetOf(map);
        bool Plays(TimingPoint p)
        {
            string set = SilentSlides.SetOf(p, own), number = p.SampleIndex == 1 ? "" : $"{p.SampleIndex}";
            return p.SampleIndex > 0 && (names.Contains(set + Slide + number) || names.Contains(set + Tick + number));
        }
        if (names.Count == 0 || !timing.TimingPoints.Any(p => !p.Uninherited && Plays(p))) return;

        const double near = 5;                  // osu! takes a line up to 5 ms after a hit for the hit's
        var sliders = map.HitObjects.Where(o => o.IsSlider).Select(o => (Start: o.Time, End: o.EndTime)).ToList();
        var heard = map.GetTimeline().TimelineObjects.Select(o => o.Time).Order()
            .Select(t => (Time: t, Line: timing.GetTimingPointAtTime(t + near).Copy())).ToList();
        bool Inside(double t) => sliders.Any(s => t > s.Start + near && t < s.End - near) && !heard.Any(h => Math.Abs(h.Time - t) <= near);

        TimingPoint? before = null;
        double sound = double.NegativeInfinity;
        foreach (var p in timing.TimingPoints.ToList())
        {
            // The line, and the one right after a tick that ended its sound.
            if (before is not null && !p.Uninherited && Inside(p.Offset) && (Plays(p) || p.Offset - sound is > 0 and <= near + 1))
            {
                if (Plays(p)) sound = p.Offset;
                (p.SampleSet, p.SampleIndex, p.Volume) = (before.SampleSet, before.SampleIndex, before.Volume);
                if (p.SameEffect(before) && timing.TimingPoints.Count(q => !q.Uninherited && Math.Abs(q.Offset - p.Offset) < 1e-6) == 1) { timing.Remove(p); continue; }
            }
            before = p;
        }
        // A hit that went by such a line gets one of its own.
        foreach (var (time, line) in heard)
        {
            var now = timing.GetTimingPointAtTime(time + near);
            if ((now.SampleSet, now.SampleIndex) == (line.SampleSet, line.SampleIndex) && Math.Abs(now.Volume - line.Volume) < 1e-6) continue;
            var added = now.Copy();
            (added.Offset, added.SampleSet, added.SampleIndex, added.Volume) = (time, line.SampleSet, line.SampleIndex, line.Volume);
            if (now.Uninherited) (added.Uninherited, added.OmitFirstBarLine, added.MpB) = (false, false, -100);
            timing.Add(added);
        }
    }
}
