using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Core.Evaluation;
using HSAssist.Core.Inference;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Core.Sounds;

namespace HSAssist.Cli;

public static partial class Commands
{
    private static readonly Dictionary<string, string> TruthLanes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = "kick", ["snare"] = "snare", ["chat"] = "hat", ["ohat"] = "hat", ["hihat"] = "hat",
    };

    /// <summary>
    /// Placement and autofill on real recordings with hand-made annotations (MDB Drums and STAR Drums,
    /// from the ADTOF experiment's items.json, with its separated drum stems). Per song: the app's
    /// transcription for the "before" (kit split + kit-confirmed ADTOF, cached per song), the true hits in
    /// one window as the user's placements, autofill, and kick, snare and hat scored outside the window
    /// (F at 50 ms), before and after.
    /// </summary>
    public static void BenchAutofillReal(RunSettings settings, string itemsPath, string stemsDir, IReadOnlyCollection<string> datasets, double windowSeconds,
                                         AutofillOptions? options = null, bool quiet = false)
    {
        string outDir = Path.Combine(settings.OutputRoot, "bench_autofill_real");
        Directory.CreateDirectory(outDir);
        using var items = JsonDocument.Parse(File.ReadAllText(itemsPath));
        var catalog = new ModelCatalog(settings.ModelsDirectory, new OnnxSessionFactory(settings.Device));
        IStemSeparator? kitSeparator = null;
        IStemSeparator? drumSeparator = null;
        string ownStems = Path.Combine(outDir, "stems");
        IDrumTranscriber? transcriber = null;
        var rows = new List<string> { "id,dataset,seconds,window_start,window_end,lane,truth,before_est,before_matched,before_f,after_est,after_matched,after_f" };
        var totals = new Dictionary<(string Dataset, string Lane), int[]>();     // truth, before est, before matched, after est, after matched
        var clock = Stopwatch.StartNew();
        int songs = 0;

        foreach (var item in items.RootElement.EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!, dataset = item.GetProperty("dataset").GetString()!;
            if (!datasets.Contains(dataset)) continue;
            // The experiment's drum stem when it made one, else the app's own separation of the mix (kept as FLAC here).
            string stemPath = Path.Combine(stemsDir, id + ".wav"), ownStem = Path.Combine(ownStems, id + ".flac");
            AudioBuffer stem;
            if (File.Exists(stemPath)) stem = AudioFile.Read(stemPath);
            else if (File.Exists(ownStem)) stem = FlacWriter.Read(ownStem, double.Parse(File.ReadAllText(ownStem + ".gain"), CultureInfo.InvariantCulture));
            else
            {
                string mixPath = item.GetProperty("mix").GetString()!;
                if (!File.Exists(mixPath)) { Console.WriteLine($"  {id}: no mix at {mixPath}, skipped"); continue; }
                drumSeparator ??= catalog.CreateDrumEnsemble(new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1, [ModelCatalog.BsRoformerSw] = 1 });
                var separated = Stopwatch.StartNew();
                stem = drumSeparator.Separate(AudioFile.Read(mixPath))["drums"];
                Directory.CreateDirectory(ownStems);
                File.WriteAllText(ownStem + ".gain", FlacWriter.Write(ownStem, stem).ToString("R", CultureInfo.InvariantCulture));
                if (!quiet) Console.WriteLine($"  {id}: separated {stem.DurationSeconds:0} s in {separated.Elapsed.TotalSeconds:0} s");
            }
            var truth = item.GetProperty("truth").EnumerateArray()
                .Select(t => (Time: t[0].GetDouble(), Lane: t[1].GetString()!))
                .Where(t => TruthLanes.ContainsKey(t.Lane))
                .GroupBy(t => TruthLanes[t.Lane]).ToDictionary(g => g.Key, g => g.Select(t => t.Time).Order().ToList());

            // The app's transcription (cached: the kit split is the slow part).
            string v1Path = Path.Combine(outDir, id + ".v1.csv");
            List<DrumHit> v1;
            if (File.Exists(v1Path))
                v1 = File.ReadAllLines(v1Path).Select(l => l.Split(','))
                    .Select(f => new DrumHit(Enum.Parse<DrumLane>(f[1]), double.Parse(f[0], CultureInfo.InvariantCulture), double.Parse(f[2], CultureInfo.InvariantCulture), 1)).ToList();
            else
            {
                kitSeparator ??= catalog.CreateSeparator(ModelCatalog.DrumSep6);
                transcriber ??= catalog.CreateTranscriber(ModelCatalog.AdtofKitTranscriber);
                var kit = kitSeparator.Separate(stem);
                v1 = transcriber.Transcribe(new DrumTranscriptionInput(stem, kit)).ToList();
                File.WriteAllLines(v1Path, v1.Select(h => FormattableString.Invariant($"{h.Time:0.00000},{h.Lane},{h.Velocity:0.000}")));
            }

            // One window, a quarter of the way in (from the start for songs too short for that).
            double seconds = stem.DurationSeconds;
            double window = Math.Min(windowSeconds, Math.Max(20, seconds / 3));
            double start = seconds >= window * 3 ? Math.Round(seconds * 0.25, 1) : 0, end = start + window;
            var placements = truth.SelectMany(t => t.Value.Where(x => x >= start && x <= end).Select(x => new Placement(t.Key, x))).ToList();
            var clips = ClipExtractor.Extract(stem);
            var fill = Autofill.Run(clips, MelFeatures.Compute(stem), placements, start, end, v1, options);
            var after = v1.Where(h => !(fill.Replaces.Contains(h.Lane) && (h.Time < start || h.Time > end))).Concat(fill.Hits).ToList();
            songs++;

            var line = new List<string>();
            foreach (string lane in new[] { "kick", "snare", "hat" })
            {
                var t = truth.GetValueOrDefault(lane, []);
                if (t.Count(x => x < start || x > end) == 0) continue;
                var counts = lane switch { "kick" => new[] { DrumLane.Kick }, "snare" => [DrumLane.Snare, DrumLane.Clap], _ => [DrumLane.ClosedHat, DrumLane.OpenHat] };
                var b = AutofillBench.Score(t, v1.Where(h => counts.Contains(h.Lane)).Select(h => h.Time), start, end);
                var a = AutofillBench.Score(t, after.Where(h => counts.Contains(h.Lane)).Select(h => h.Time), start, end);
                rows.Add(FormattableString.Invariant($"{id},{dataset},{seconds:0.0},{start:0.0},{end:0.0},{lane},{b.Truth},{b.Estimate},{b.Matched},{b.F:0.000},{a.Estimate},{a.Matched},{a.F:0.000}"));
                var sum = totals.TryGetValue((dataset, lane), out var s) ? s : totals[(dataset, lane)] = new int[5];
                sum[0] += b.Truth; sum[1] += b.Estimate; sum[2] += b.Matched; sum[3] += a.Estimate; sum[4] += a.Matched;
                line.Add($"{lane} {b.F:0.00}->{a.F:0.00}");
            }
            if (!quiet) Console.WriteLine($"  {id,-12} {seconds,5:0} s, window {start:0}-{end:0} s ({placements.Count} placed): {string.Join(", ", line)}");
        }
        kitSeparator?.Dispose();
        drumSeparator?.Dispose();
        transcriber?.Dispose();

        string csv = Path.Combine(outDir, "scores.csv");
        File.WriteAllLines(csv, rows);
        Console.WriteLine();
        Console.WriteLine($"  {"dataset",-8} {"lane",-6} {"truth",6} {"before F",9} {"after F",8}   (all songs pooled, outside the window, 50 ms)");
        foreach (var ((dataset, lane), s) in totals.OrderBy(kv => kv.Key.Dataset).ThenBy(kv => Array.IndexOf(new[] { "kick", "snare", "hat" }, kv.Key.Lane)))
        {
            static double F(int truth, int est, int matched) => truth + est == 0 ? 0 : 2.0 * matched / (truth + est);
            Console.WriteLine($"  {dataset,-8} {lane,-6} {s[0],6} {F(s[0], s[1], s[2]),9:F3} {F(s[0], s[3], s[4]),8:F3}");
        }
        Console.WriteLine($"  {songs} songs in {clock.Elapsed.TotalMinutes:F1} min; per song and lane in {csv}");
    }
}
