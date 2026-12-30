using System.Text.Json;
using HSAssist.Core.IO;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// What the mapset takes of the size osu! allows. A dry run measures it; what each of its files holds is kept in the project's
/// folder, so another format or length limit shows about what it would save before the next one.
/// </summary>
public static class ExportSize
{
    /// <summary>What a size is of.</summary>
    public enum Kind
    {
        /// <summary>The mapset as it is.</summary>
        Now,
        /// <summary>The mapset with the last dry run's files, which can be written.</summary>
        AfterWriting,
        /// <summary>The same with other settings than that dry run had: worked out, not measured.</summary>
        About,
    }

    public sealed record Reading(MapsetSize Size, Kind Kind);

    /// <summary>The last dry run: what it would make of the mapset, with which settings, and what is in its files.</summary>
    internal sealed record Measured(string Mapset, MapsetSize Size, SampleFormat Format, Dictionary<string, double> Limits, List<ExportedSound> Sounds, bool Written);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly FileCache<Measured> Files = new(path => JsonSerializer.Deserialize<Measured>(AtomicFile.ReadAllText(path), Json) ?? throw new JsonException("The file holds nothing."));

    private const string FileName = "size.json";
    /// <summary>The last dry run's; those of other mapsets are put aside (<see cref="PerMapset"/>).</summary>
    private static string PathOf(ProjectSession p) => Path.Combine(OsuEndpoints.WorkFolder(p), FileName);

    /// <summary>The last dry run for a mapset (null: none, or it cannot be read: the next one writes it anew).</summary>
    private static Measured? Last(ProjectSession p, string mapset)
    {
        return In(PathOf(p), mapset) ?? In(PerMapset.PathOf(OsuEndpoints.WorkFolder(p), mapset, FileName), mapset);
    }
    private static Measured? In(string path, string mapset) => Read(path) is { } last && string.Equals(last.Mapset, mapset, StringComparison.OrdinalIgnoreCase) ? last : null;

    private static Measured? Read(string path)
    {
        try { return AtomicFile.Exists(path) && Files.Get(path) is { Size: not null, Sounds: not null, Format: not null, Limits: not null } last ? last : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Keep(ProjectSession p, OsuEndpoints.OsuSettings settings, ApplyPlan plan)
    {
        string mapset = plan.Options.MapsetFolder;
        if (plan.Size is { } size) Save(p, new(mapset, size, settings.Format, new(settings.Limits), [.. plan.Sounds], Written: false));
        // It could not be measured, and what was before is not so any more.
        else foreach (string path in new[] { PathOf(p), PerMapset.PathOf(OsuEndpoints.WorkFolder(p), mapset, FileName) }) if (In(path, mapset) is not null) File.Delete(path);
    }

    /// <summary>The last dry run's files are in the mapset now.</summary>
    internal static void Written(ProjectSession p, string mapset) { if (Last(p, mapset) is { } last) Save(p, last with { Written = true }); }

    /// <summary>A backup is back in the mapset: the last dry run's files are not in it (any more).</summary>
    internal static void Restored(ProjectSession p, string mapset) { if (Last(p, mapset) is { Written: true } last) Save(p, last with { Written = false }); }

    // Only a help for the next look at it: a disk that is full must not take the dry run with it.
    private static void Save(ProjectSession p, Measured measured)
    {
        string folder = OsuEndpoints.WorkFolder(p);
        try
        {
            if (Read(PathOf(p)) is { } last && !string.Equals(last.Mapset, measured.Mapset, StringComparison.OrdinalIgnoreCase)) PerMapset.PutAside(folder, last.Mapset, FileName);
            AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(measured, Json));
            PerMapset.TakenBack(folder, measured.Mapset, FileName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool Same(Measured last, OsuEndpoints.OsuSettings settings) =>
        last.Format == settings.Format && last.Limits.Count == settings.Limits.Count && last.Limits.All(l => settings.Limits.TryGetValue(l.Key, out double now) && now == l.Value);

    /// <summary>The mapset's size with these settings. Reads (and packs) its files, so not for the UI thread. Null: it cannot be read.</summary>
    /// <param name="plan">The dry run that can be written now, if there is one.</param>
    public static Reading? Of(ProjectSession p, OsuEndpoints.OsuSettings settings, ApplyPlan? plan = null)
    {
        if (settings.MapsetFolder is not { } mapset || !Directory.Exists(mapset)) return null;
        if (plan?.Size is { } planned) return new(planned, Kind.AfterWriting);
        try
        {
            if (Last(p, mapset) is not { } last || last.Written && Same(last, settings)) return new(MapsetSize.Of(mapset), Kind.Now);
            // What was written may have changed since (a new song file, a video): what is there counts, and what the settings change in it.
            var size = last.Written ? MapsetSize.Of(mapset) : last.Size;
            return new(size.With(last.Sounds, last.Format, settings.Format, settings.Limits), Kind.About);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What length limits would do for a track, from the last dry run's files.</summary>
    /// <param name="Longest">Its longest sound without a limit, in seconds.</param>
    /// <param name="Saved">For each limit asked for: about how many bytes it takes off the mapset, against none. Less than 0: it adds some, as an OGG that went in as it is becomes a WAV.</param>
    public sealed record Savings(double Longest, IReadOnlyDictionary<double, long> Saved);

    /// <summary>What each of <paramref name="seconds"/> as the limit would save, by track. Tracks the last dry run had no sound of are not in it.</summary>
    public static Dictionary<string, Savings> SavingsOf(ProjectSession p, OsuEndpoints.OsuSettings settings, IReadOnlyCollection<double> seconds)
    {
        var found = new Dictionary<string, Savings>(StringComparer.OrdinalIgnoreCase);
        if (settings.MapsetFolder is not { } mapset || Last(p, mapset) is not { } last) return found;
        foreach (string track in last.Sounds.SelectMany(s => s.Parts).SelectMany(x => x.Tracks).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var its = last.Sounds.Where(s => s.Parts.Any(x => x.Tracks.Contains(track, StringComparer.OrdinalIgnoreCase))).ToList();
            var limits = new Dictionary<string, double>(settings.Limits, StringComparer.OrdinalIgnoreCase);
            long Bytes() => its.Sum(s => s.With(last.Format, settings.Format, limits));
            limits.Remove(track);
            long whole = Bytes();
            found[track] = new(its.SelectMany(s => s.Parts).Where(x => x.Tracks.Contains(track, StringComparer.OrdinalIgnoreCase)).Max(x => x.Full),
                               seconds.Distinct().ToDictionary(limit => limit, limit => { limits[track] = limit; return whole - Bytes(); }));
        }
        return found;
    }
}
