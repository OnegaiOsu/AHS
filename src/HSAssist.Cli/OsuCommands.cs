using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HSAssist.Osu;

namespace HSAssist.Cli;

/// <summary>
/// <c>hsassist osu ...</c>: the osu! export layer. Reads mapsets in place, writes only under the
/// output folder (out/osu by default), never into an osu! Songs folder.
/// </summary>
public static class OsuCommands
{
    private const string Usage = """
        hsassist osu roundtrip <.osu file or folder>... [--show 5] [--dump changes.tsv]
            Decode and re-encode every .osu with Mapping Tools (read-only) and count the lines that change.
        hsassist osu export-project <HSAssist project folder> <mapset folder> [--diff name] [--out dir] [--velocity-step 0.25]
            Copy the mapset under --out, turn the project's hits into layers (one per lane and velocity step,
            default slot table) and run the packed standard export against a copy of one standard difficulty.
        """;

    public static int Run(CommandLine arguments, string repositoryRoot)
    {
        string? verb = arguments.Positional.FirstOrDefault();
        var rest = arguments.Positional.Skip(1).ToList();
        switch (verb)
        {
            case "roundtrip" when rest.Count > 0:
                return RoundTrip(rest, int.Parse(arguments.Get("show", "5"), CultureInfo.InvariantCulture), arguments.GetOrNull("dump"));
            case "export-project" when rest.Count == 2:
                return ExportProject(rest[0], rest[1], arguments.GetOrNull("diff"),
                    arguments.Get("out", Path.Combine(repositoryRoot, "out", "osu")),
                    double.Parse(arguments.Get("velocity-step", "0.25"), CultureInfo.InvariantCulture));
            default:
                Console.WriteLine(Usage);
                return verb is null or "help" ? 0 : 2;
        }
    }

    private static int RoundTrip(List<string> paths, int show, string? dump)
    {
        var files = paths.SelectMany(p => Directory.Exists(p)
            ? Directory.EnumerateFiles(p, "*.osu", SearchOption.AllDirectories)
            : [p]).ToList();
        var timer = Stopwatch.StartNew();
        var results = files.Select(OsuRoundTrip.Check).ToList();

        int identical = results.Count(r => r.Identical), failed = results.Count(r => r.Error is not null);
        Console.WriteLine($"{files.Count} .osu files in {timer.Elapsed.TotalSeconds:F1} s: {identical} identical, " +
                          $"{results.Count - identical - failed} changed, {failed} failed to decode or encode");
        long lines = results.Sum(r => (long)r.Lines);
        long changed = results.Sum(r => (long)r.Removed.Count);
        Console.WriteLine($"{lines} lines, {changed} removed or changed ({(lines == 0 ? 0 : 100.0 * changed / lines):F3} %), " +
                          $"{results.Sum(r => (long)r.Added.Count)} added or changed");

        Console.WriteLine("Changed lines by section (files, removed, added):");
        foreach (var section in results.SelectMany(r => r.Removed.Concat(r.Added).Select(l => (r.Path, l.Section)))
                     .GroupBy(x => x.Section).OrderByDescending(g => g.Count()))
        {
            int filesHit = section.Select(x => x.Path).Distinct().Count();
            int removed = results.Sum(r => r.Removed.Count(l => l.Section == section.Key));
            int added = results.Sum(r => r.Added.Count(l => l.Section == section.Key));
            Console.WriteLine($"  {section.Key,-16} {filesHit,6} {removed,8} {added,8}");
        }

        if (dump is not null)
        {
            using var writer = new StreamWriter(dump);
            foreach (var r in results.Where(r => !r.Identical))
            {
                if (r.Error is not null) writer.WriteLine($"{r.Path}\t!\t\t{r.Error}");
                foreach (var l in r.Removed) writer.WriteLine($"{r.Path}\t-\t{l.Section}\t{l.Text}");
                foreach (var l in r.Added) writer.WriteLine($"{r.Path}\t+\t{l.Section}\t{l.Text}");
            }
            Console.WriteLine($"Every changed line: {dump}");
        }

        foreach (var r in results.Where(r => !r.Identical).Take(show))
        {
            Console.WriteLine();
            Console.WriteLine(Path.GetFileName(r.Path));
            if (r.Error is not null) { Console.WriteLine($"  error: {r.Error}"); continue; }
            foreach (var l in r.Removed.Take(4)) Console.WriteLine($"  - {l.Section} {Clip(l.Text)}");
            foreach (var l in r.Added.Take(4)) Console.WriteLine($"  + {l.Section} {Clip(l.Text)}");
        }
        return 0;
    }

    private static string Clip(string text) => text.Length > 110 ? text[..110] + "…" : text;

    // Default slot table (the feature doc's example, extended to every lane type).
    private static readonly Dictionary<string, (OsuSampleSet Set, OsuHitsound Sound)> Slots = new()
    {
        ["kick"] = (OsuSampleSet.Drum, OsuHitsound.Normal),
        ["snare"] = (OsuSampleSet.Normal, OsuHitsound.Clap),
        ["clap"] = (OsuSampleSet.Normal, OsuHitsound.Clap),
        ["hat"] = (OsuSampleSet.Soft, OsuHitsound.Whistle),
        ["openhat"] = (OsuSampleSet.Soft, OsuHitsound.Finish),
        ["tom"] = (OsuSampleSet.Drum, OsuHitsound.Whistle),
        ["crash"] = (OsuSampleSet.Soft, OsuHitsound.Finish),
        ["ride"] = (OsuSampleSet.Soft, OsuHitsound.Whistle),
    };

    private static string LaneType(string drumLane) => drumLane switch
    {
        "ClosedHat" => "hat",
        "LowTom" or "MidTom" or "HighTom" => "tom",
        _ => drumLane.ToLowerInvariant(),
    };

    private static int ExportProject(string projectFolder, string mapsetFolder, string? diff, string outRoot, double velocityStep)
    {
        // 1. Work on a copy of the mapset.
        string name = Path.GetFileName(Path.GetFullPath(mapsetFolder).TrimEnd('\\', '/'));
        string root = Path.Combine(outRoot, name);
        string copy = Path.Combine(root, "mapset");
        string songs = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(mapsetFolder).TrimEnd('\\', '/'))!);
        if (Path.GetFullPath(root).StartsWith(songs.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"--out must not be inside {songs}: this command never writes next to the real mapsets.");
            return 1;
        }
        if (Directory.Exists(copy)) Directory.Delete(copy, recursive: true);
        long bytes = CopyFolder(mapsetFolder, copy);
        Console.WriteLine($"Copied the mapset to {copy} ({bytes / 1e6:F1} MB)");

        var standard = Directory.EnumerateFiles(copy, "*.osu")
            .Where(f => File.ReadLines(f).Any(l => l.Replace(" ", "") == "Mode:0"))
            .ToList();
        string? basePath = diff is null
            ? standard.FirstOrDefault()
            : standard.FirstOrDefault(f => Path.GetFileName(f).Contains($"[{diff}]", StringComparison.OrdinalIgnoreCase));
        if (basePath is null)
        {
            Console.Error.WriteLine("No standard (Mode: 0) difficulty found" + (diff is null ? "." : $" named {diff}."));
            return 1;
        }
        Console.WriteLine($"Base difficulty: {Path.GetFileName(basePath)}");

        // 2. The project's hits become layers: one per lane and velocity step.
        var layers = LayersFromProject(projectFolder, velocityStep);
        Console.WriteLine($"{layers.Count} layers, {layers.Sum(l => l.TimesMs.Count)} hits:");
        foreach (var layer in layers)
            Console.WriteLine($"  {layer.Name,-16} {layer.SampleSet,-6} {layer.Hitsound,-7} vol {layer.Volume:F2} {layer.TimesMs.Count,5} hits  {Path.GetFileName(layer.SamplePath)}");

        // 3. Export into its own folder, then read it back.
        string exportFolder = Path.Combine(root, "export");
        if (Directory.Exists(exportFolder)) Directory.Delete(exportFolder, recursive: true);
        var timer = Stopwatch.StartNew();
        var result = StandardExport.Run(layers, new StandardExportOptions
        {
            BaseBeatmapPath = basePath,
            OutputFolder = exportFolder,
            SchemaPath = Path.Combine(root, "sample-schema.json"),
        });
        Console.WriteLine();
        Console.WriteLine($"Exported in {timer.Elapsed.TotalSeconds:F2} s: {Path.GetFileName(result.BeatmapPath)}");
        Console.WriteLine($"  {result.Moments} objects, {result.CustomIndices} custom indices, {result.IndexChanges} index changes, " +
                          $"{result.SampleFiles.Count} sample files ({result.SampleFiles.Sum(f => new FileInfo(Path.Combine(exportFolder, f)).Length) / 1e6:F2} MB)");
        Console.WriteLine($"  files: {string.Join(", ", result.SampleFiles)}");
        foreach (string warning in result.Warnings) Console.WriteLine($"  warning: {warning}");

        var check = ExportCheck.Run(result, layers);
        Console.WriteLine();
        Console.WriteLine("Read back:");
        Console.WriteLine($"  hits with an object within 15 ms: {check.HitsPlaced} of {check.Hits}");
        Console.WriteLine($"  sample lookups that find an exported file: {check.LookupsFound} of {check.Lookups}");
        Console.WriteLine($"  skin fallbacks: {(check.MissingFiles.Count == 0 ? "none" : string.Join(", ", check.MissingFiles))}");
        Console.WriteLine($"  exported files no object uses: {(check.UnusedFiles.Count == 0 ? "none" : string.Join(", ", check.UnusedFiles))}");
        Console.WriteLine($"  green-line volume at objects: lowest {check.MinVolume:F0} %, highest index {check.MaxIndex}");
        Console.WriteLine($"  exported .osu round trip: {(check.RoundTrip.Identical ? "identical" : $"{check.RoundTrip.Removed.Count} lines differ")}");

        var clashes = result.SampleFiles.Where(f => File.Exists(Path.Combine(mapsetFolder, f))).ToList();
        Console.WriteLine($"  files that already exist in the real mapset under the same name: {(clashes.Count == 0 ? "none" : string.Join(", ", clashes))}");
        return 0;
    }

    private static List<OsuLayer> LayersFromProject(string projectFolder, double velocityStep)
    {
        using var refine = JsonDocument.Parse(File.ReadAllText(Path.Combine(projectFolder, "refine.json")));
        string? SampleFor(string type)
        {
            if (refine.RootElement.TryGetProperty("laneSamples", out var picked) && picked.ValueKind == JsonValueKind.Object
                && picked.TryGetProperty(type, out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
                return list[0].GetString();
            if (refine.RootElement.TryGetProperty("autoSamples", out var auto) && auto.ValueKind == JsonValueKind.Object
                && auto.TryGetProperty(type, out var path))
                return path.GetString();
            return null;
        }

        using var hitsFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(projectFolder, "hits.json")));
        var hits = hitsFile.RootElement.EnumerateArray().Select(h => (
            Type: LaneType(h.GetProperty("lane").GetString()!),
            Seconds: h.TryGetProperty("snapped", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : h.GetProperty("time").GetDouble(),
            Velocity: h.TryGetProperty("velocity", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 1.0)).ToList();

        var order = Slots.Keys.ToList();
        var layers = new List<OsuLayer>();
        foreach (var lane in hits.GroupBy(h => h.Type).OrderBy(g => order.IndexOf(g.Key) is var i && i < 0 ? 99 : i))
        {
            if (!Slots.TryGetValue(lane.Key, out var slot) || SampleFor(lane.Key) is not { } sample)
            {
                Console.WriteLine($"  skipped lane {lane.Key}: no slot or no sample ({lane.Count()} hits)");
                continue;
            }
            foreach (var level in lane.GroupBy(h => Quantise(h.Velocity, velocityStep)).OrderByDescending(g => g.Key))
                layers.Add(new OsuLayer($"{lane.Key} {level.Key:F2}", slot.Set, slot.Sound, sample,
                    level.Select(h => Math.Round(h.Seconds * 1000, 3)).OrderBy(t => t).ToList())
                {
                    Priority = order.IndexOf(lane.Key),
                    Volume = level.Key,
                });
        }
        return layers;
    }

    private static double Quantise(double velocity, double step) =>
        step <= 0 ? Math.Clamp(velocity, 0, 1) : Math.Clamp(Math.Ceiling(velocity / step - 1e-9) * step, step, 1);

    private static long CopyFolder(string from, string to)
    {
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            bytes += new FileInfo(file).Length;
        }
        return bytes;
    }
}
