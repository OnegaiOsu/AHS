using System.Globalization;

namespace HSAssist.Osu;

/// <summary>What a dry run found, in the words and the order the export window says it: dropped hits first, then the other warnings.</summary>
/// <param name="Files">Files the write creates, replaces or removes.</param>
/// <param name="Bytes">What the written files take.</param>
/// <param name="OnObjects">Hits that land on an object, over all difficulties that are written to (sounds at one moment are one hit).</param>
/// <param name="OnTicks">Hits that land on none and play on a slider tick.</param>
/// <param name="Dropped">Hits that land on none and are not heard.</param>
/// <param name="DroppedLines">One line for each difficulty that loses hits.</param>
/// <param name="Warnings">The other warnings, without their codes.</param>
public sealed record ExportSummary(int Files, int New, int Replaced, int Removed, long Bytes, int OnObjects, int OnTicks, int Dropped,
                                   IReadOnlyList<string> DroppedLines, IReadOnlyList<string> Warnings)
{
    /// <summary>The code of the warning about hits on no object (its lines are <see cref="DroppedLines"/>).</summary>
    private const string OnNoObject = "E7";

    public static ExportSummary Of(ApplyPlan plan)
    {
        int Count(string action) => plan.Files.Count(f => f.Action == action);
        long bytes = plan.Files.Where(f => f.Source is not null).Sum(f => new FileInfo(f.Source!) is { Exists: true } file ? file.Length : 0);
        var read = plan.Difficulties.Where(d => d.Error is null).ToList();
        var losing = read.Where(d => d.Dropped > 0).ToList();
        string where = plan.Options.HitsOnNoObject ? "no object or slider tick" : "no object";
        return new(plan.Files.Count, Count("new"), Count("replace"), Count("remove"), bytes, read.Sum(d => d.Matched), read.Sum(d => d.OnTicks), losing.Sum(d => d.Dropped),
            [.. losing.Select(d => $"{d.Version}: {N(d.Dropped)} of {N(d.SourceHits)} hits land on {where} and are dropped")],
            [.. plan.Warnings.Where(w => w.Code != OnNoObject).Select(w => w.Text)]);
    }

    /// <summary>"6,120 hits on objects  ·  12 on slider ticks  ·  40 dropped".</summary>
    public string HitsText => $"{N(OnObjects)} hits on objects  ·  {(OnTicks > 0 ? $"{N(OnTicks)} on slider ticks  ·  " : "")}{N(Dropped)} dropped";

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
