using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HSAssist.Core;
using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Core.Evaluation;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Sounds;

namespace HSAssist.Cli;

public static partial class Commands
{
    /// <summary>
    /// Placement and autofill, measured: renders <see cref="AutofillBench"/>'s song (known hits),
    /// runs the full pipeline on it (separation, kit split, ADTOF) for the "before", then for each
    /// window places the true hits inside it, as a user would, autofills the rest, and scores kick,
    /// clap and hat outside the window (F at 50 ms) before and after.
    /// </summary>
    public static void BenchAutofill(RunSettings settings, DrumPipeline pipeline, string? kick, string? clap, string? hat,
                                     string? windows, bool reuse)
    {
        string outDir = Path.Combine(settings.OutputRoot, "bench_autofill");
        Directory.CreateDirectory(outDir);
        var samples = BenchSamples(kick, clap, hat);
        samples["clap"] = samples["snare"];
        samples.Remove("snare");
        var (song, truth) = AutofillBench.Render(samples);
        string songPath = Path.Combine(outDir, "song.wav");
        AudioFile.WriteWav(songPath, song);
        File.WriteAllText(Path.Combine(outDir, "truth.json"), JsonSerializer.Serialize(truth));
        Console.WriteLine($"  Song: {song.DurationSeconds:F0} s at 128 BPM, " + string.Join(", ", truth.Select(t => $"{t.Value.Count} {t.Key}")) + $" -> {songPath}");

        var timer = Stopwatch.StartNew();
        var stems = reuse ? LoadStems(outDir) : null;
        var result = pipeline.Run(song, new SyncProgress<PipelineProgress>(_ => { }), null, stems);
        if (stems is null)
        {
            AudioFile.WriteWav(Path.Combine(outDir, "drums.wav"), result.DrumStem);
            foreach (string stem in result.Kit.Names) AudioFile.WriteWav(Path.Combine(outDir, $"kit_{stem}.wav"), result.Kit[stem]);
        }
        Console.WriteLine($"  Pipeline (separation, kit split, transcription): {timer.Elapsed.TotalSeconds:F0} s");

        timer.Restart();
        var clips = ClipExtractor.Extract(result.DrumStem);
        var mel = MelFeatures.Compute(result.DrumStem);
        Console.WriteLine($"  {clips.Count} attacks in the drum stem ({timer.Elapsed.TotalSeconds:F1} s)");
        var v1 = result.TranscribedHits;

        var spans = (windows ?? "31:51,31:61,16:76").Split(',').Select(w => w.Split(':'))
            .Select(w => (Start: double.Parse(w[0], CultureInfo.InvariantCulture), End: double.Parse(w[1], CultureInfo.InvariantCulture))).ToList();
        Console.WriteLine();
        Console.WriteLine($"  {"window",-12} {"lane",-5} {"before F",9} {"after F",8}   {"truth",5} {"before",6} {"after",6}   (outside the window, 50 ms)");
        foreach (var (start, end) in spans)
        {
            var placements = truth.SelectMany(t => t.Value.Where(x => x >= start && x <= end).Select(x => new Placement(t.Key, x))).ToList();
            timer.Restart();
          foreach (bool keep in new[] { false, true })
          {
            timer.Restart();
            var fill = Autofill.Run(clips, mel, placements, start, end, v1, keep ? new AutofillOptions() : new AutofillOptions(KeepUnmatched: false, MinShare: 0, AddShare: 0, AddFactor: 1.5));
            double ms = timer.Elapsed.TotalMilliseconds;
            Console.WriteLine($"  {(keep ? "correct v1 (keep its hits where no attack was judged)" : "replace v1 outside the window")}");
            var after = v1.Where(h => !(fill.Replaces.Contains(h.Lane) && (h.Time < start || h.Time > end))).Concat(fill.Hits).ToList();
            foreach (string lane in AutofillBench.Lanes)
            {
                var lanes = AutofillBench.Counts(lane);
                var b = AutofillBench.Score(truth[lane], v1.Where(h => lanes.Contains(h.Lane)).Select(h => h.Time), start, end);
                var a = AutofillBench.Score(truth[lane], after.Where(h => lanes.Contains(h.Lane)).Select(h => h.Time), start, end);
                Console.WriteLine($"  {$"{start:0}-{end:0} s",-12} {lane,-5} {b.F,9:F3} {a.F,8:F3}   {a.Truth,5} {b.Estimate,6} {a.Estimate,6}");
            }
            Console.WriteLine($"  {"",-12} {placements.Count} placements, {fill.Examples} examples, {fill.Attacks} attacks outside, " +
                              $"{fill.Unknown} unlike the window; filled {string.Join(", ", fill.Lanes)} in {ms:F0} ms");
          }
        }
        // How many true hits have an attack the autofill can label at all.
        var events = truth.SelectMany(t => t.Value).Order().ToList();
        int withAttack = events.Count(t => clips.Any(c => Math.Abs(c.Time - t) <= 0.035));
        Console.WriteLine($"  {withAttack} of {events.Count} true hits ({100.0 * withAttack / events.Count:F0}%) have an attack within 35 ms in the drum stem");
    }
}
