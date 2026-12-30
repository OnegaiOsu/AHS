using System.Globalization;

namespace HSAssist.Osu;

/// <summary>A track with sounds in files that were limited: how many files, and by how much at worst (dB).</summary>
public sealed record LimitedTrack(string Track, int Files, double WorstDb);

/// <summary>What a dry run found, in the words and the order the export window says it: dropped hits first, then the other warnings.</summary>
/// <param name="Files">Files the write creates, replaces or removes.</param>
/// <param name="Bytes">What the written files take.</param>
/// <param name="OnObjects">Hits that land on an object, over all difficulties that are written to (sounds at one moment are one hit).</param>
/// <param name="OnTicks">Hits that land on none and play on a slider tick.</param>
/// <param name="Dropped">Hits that land on none and are not heard.</param>
/// <param name="DroppedLines">One line for each difficulty that loses hits.</param>
/// <param name="Warnings">The other warnings: first what costs something, then what is only good to know.</param>
public sealed record ExportSummary(int Files, int New, int Replaced, int Removed, long Bytes, int OnObjects, int OnTicks, int Dropped,
                                   IReadOnlyList<string> DroppedLines, IReadOnlyList<ApplyWarning> Warnings)
{
    /// <summary>The files whose sounds were too loud together and were held down: how many, by how much half of them are (or less), and at worst (dB).</summary>
    public (int Files, double TypicalDb, double WorstDb) Limited { get; init; }

    /// <summary>How many circles the preview has that is written, and whether nothing else gets the hitsounds (null: none is written).</summary>
    public (int Circles, bool Alone)? Preview { get; init; }

    /// <summary>"hs-preview: 1,234 circles".</summary>
    public string? PreviewText => Preview is { } preview ? $"{PreviewExport.DefaultDifficultyName}: {N(preview.Circles)} circle{(preview.Circles == 1 ? "" : "s")}" : null;

    /// <summary>The tracks that have a sound in one of those, the worst first.</summary>
    public IReadOnlyList<LimitedTrack> LimitedTracks { get; init; } = [];

    /// <summary>"484 files limited, usually by 2.6 dB, at most 8.2 dB" (null: none).</summary>
    public string? LimitedText => Limited switch
    {
        (0, _, _) => null,
        (1, _, var worst) => $"1 file limited, by {Db(worst)}",
        var (files, typical, worst) => Db(typical) == Db(worst) ? $"{N(files)} files limited, by {Db(worst)}" : $"{N(files)} files limited, usually by {Db(typical)}, at most {Db(worst)}",
    };

    public static string Db(double db) => db.ToString("0.0", CultureInfo.InvariantCulture) + " dB";

    /// <summary>The code of the warning about hits on no object (its lines are <see cref="DroppedLines"/>).</summary>
    private const string OnNoObject = "E7";

    public static ExportSummary Of(ApplyPlan plan)
    {
        int Count(string action) => plan.Files.Count(f => f.Action == action);
        long bytes = plan.Files.Where(f => f.Source is not null).Sum(f => new FileInfo(f.Source!) is { Exists: true } file ? file.Length : 0);
        var read = plan.Difficulties.Where(d => d.Error is null).ToList();
        var losing = read.Where(d => d.Dropped > 0).ToList();
        string where = plan.Options.HitsOnNoObject ? "no object or slider tick" : "no object";
        double[] limited = [.. plan.Sounds.Select(s => s.LimitedDb).Where(db => db > 0).Order()];
        return new(plan.Files.Count, Count("new"), Count("replace"), Count("remove"), bytes, read.Sum(d => d.Matched), read.Sum(d => d.OnTicks), losing.Sum(d => d.Dropped),
            [.. losing.Select(d => $"{d.Version}: {N(d.Dropped)} of {N(d.SourceHits)} hits dropped ({where} there)")],
            // In a list, without the full stop that some have where they are said alone.
            [.. plan.Warnings.Where(w => w.Code != OnNoObject).OrderBy(w => w.Note).Select(w => w with { Text = w.Text.TrimEnd('.') })])
        {
            Preview = plan.Preview is { } preview && plan.Files.Any(f => f.Source == preview.BeatmapPath) ? (preview.Objects, plan.Difficulties.Count == 0) : null,
            Limited = limited.Length == 0 ? default : (limited.Length, limited[limited.Length / 2], limited[^1]),
            LimitedTracks = [.. plan.Sounds.Where(s => s.LimitedDb > 0).SelectMany(s => s.Parts.SelectMany(p => p.Tracks).Distinct(StringComparer.OrdinalIgnoreCase).Select(t => (Track: t, s.LimitedDb)))
                .GroupBy(x => x.Track, StringComparer.OrdinalIgnoreCase).Select(g => new LimitedTrack(g.Key, g.Count(), g.Max(x => x.LimitedDb))).OrderByDescending(t => t.WorstDb).ThenByDescending(t => t.Files)],
        };
    }

    /// <summary>"6,120 hits on objects  ·  12 on slider ticks  ·  40 dropped"; with only a preview, what that has.</summary>
    public string HitsText => Preview is { Alone: true } ? PreviewText! : $"{LandedText}  ·  {N(Dropped)} dropped";

    /// <summary>The same without the dropped ones, beside <see cref="DroppedLines"/>, which count them.</summary>
    public string LandedText => $"{N(OnObjects)} hits on objects{(OnTicks > 0 ? $"  ·  {N(OnTicks)} on slider ticks" : "")}";

    /// <summary>"37 files (30 new, 5 replaced, 2 removed), 3.2 MB".</summary>
    public string FilesText
    {
        get
        {
            var parts = new[] { (New, "new"), (Replaced, "replaced"), (Removed, "removed") }.Where(p => p.Item1 > 0).Select(p => $"{N(p.Item1)} {p.Item2}");
            return Files == 0 ? "no files" : $"{N(Files)} file{(Files == 1 ? "" : "s")} ({string.Join(", ", parts)}), {Size(Bytes)}";
        }
    }

    public static string Size(long bytes) => bytes < 1024 * 1024
        ? $"{(bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture)} KB"
        : $"{(bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB";

    /// <summary>"1,234", as every number in the export window is written.</summary>
    public static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
