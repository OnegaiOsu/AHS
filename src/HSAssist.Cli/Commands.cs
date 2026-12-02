using System.Diagnostics;
using System.Text.Json;
using HSAssist.Core;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Evaluation;
using HSAssist.Core.Inference;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;

namespace HSAssist.Cli;

public static partial class Commands
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static void Beats(string audioPath, RunSettings settings)
    {
        string outDir = Paths.SongOutputFolder(settings.OutputRoot, audioPath);
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"\n== {audioPath}");

        var timer = Stopwatch.StartNew();
        var mix = AudioFile.Read(audioPath);
        double decodeSeconds = timer.Elapsed.TotalSeconds;
        Console.WriteLine($"  decoded {mix.DurationSeconds:F1} s at {mix.SampleRate} Hz in {decodeSeconds:F2} s");

        var catalog = new ModelCatalog(settings.ModelsDirectory, new OnnxSessionFactory(settings.Device));
        timer.Restart();
        using var tracker = catalog.CreateBeatTracker();
        double loadSeconds = timer.Elapsed.TotalSeconds;

        timer.Restart();
        var beats = BeatStage.Run(tracker, mix);
        double beatSeconds = timer.Elapsed.TotalSeconds;
        var grid = beats.Grid;
        Console.WriteLine($"  beat grid in {beatSeconds:F2} s (model load {loadSeconds:F2} s): {Describe(grid)}");

        var report = new Dictionary<string, object?>
        {
            ["audio"] = audioPath,
            ["durationSeconds"] = mix.DurationSeconds,
            ["timings"] = new { decodeSeconds, modelLoadSeconds = loadSeconds, beatSeconds },
            ["grid"] = GridSummary(grid),
            ["detected"] = new { beats = beats.Detected.Beats.Length, downbeats = beats.Detected.Downbeats.Length },
        };

        var reference = OsuTimingReference.FindFor(audioPath, mix.DurationSeconds);
        if (reference is not null)
        {
            var scores = ScoreAgainst(reference, beats);
            report["osuReference"] = scores;
            Console.WriteLine($"  vs osu! timing ({reference.TimingPointCount} timing points, {Path.GetFileName(reference.BeatmapPath)}):");
            foreach (var (name, score) in scores)
                Console.WriteLine($"    {name,-14} F {score.FMeasure:F3}  mean {score.MeanErrorMs,6:F1} ms  median|e| {score.MedianAbsErrorMs,5:F1} ms  p95|e| {score.P95AbsErrorMs,5:F1} ms  within 10 ms {score.WithinTenMsShare:P0}");
        }

        File.WriteAllText(Path.Combine(outDir, "beats.json"), JsonSerializer.Serialize(report, Json));
        File.WriteAllText(Path.Combine(outDir, "grid.json"), JsonSerializer.Serialize(new
        {
            grid.BeatsPerBar,
            grid.Origin,
            beatTimes = grid.BeatTimes,
            detectedBeats = beats.Detected.Beats,
            detectedDownbeats = beats.Detected.Downbeats,
        }, Json));
        AudioFile.WriteWav(Path.Combine(outDir, "beats_click.wav"), BeatStage.RenderClicks(mix, grid));
        Console.WriteLine($"  wrote {outDir}");
    }

    /// <summary>
    /// Scores a run's hits against a hand-corrected MIDI file (drums.mid fixed in a DAW, tick 0 at bar 1),
    /// optionally only within a bar range, for one or more output folders of the same song.
    /// </summary>
    public static void Score(string truthMidi, IReadOnlyList<string> songFolders, string? bars)
    {
        foreach (string folder in songFolders)
        {
            var gridJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "grid.json"))).RootElement;
            var grid = new BeatGrid(gridJson.GetProperty("beatTimes").EnumerateArray().Select(e => e.GetDouble()).ToList(),
                gridJson.GetProperty("BeatsPerBar").GetInt32(), [], double.MaxValue);
            var truth = DrumScore.ReadTruth(truthMidi, grid);
            var estimate = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "hits.json"))).RootElement.EnumerateArray()
                .Select(h => (DrumScore.GroupOf(Enum.Parse<DrumLane>(h.GetProperty("lane").GetString()!)),
                              h.TryGetProperty("snapped", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : h.GetProperty("time").GetDouble()))
                .ToList();

            double from = double.MinValue, to = double.MaxValue;
            if (bars is not null)
            {
                var parts = bars.Split('-');
                from = grid.TimeAt((int.Parse(parts[0]) - 1) * grid.BeatsPerBar);
                to = grid.TimeAt(int.Parse(parts[1]) * grid.BeatsPerBar);
            }
            Console.WriteLine();
            Console.WriteLine($"{folder}{(bars is null ? "" : $"  (bars {bars})")}");
            Console.WriteLine($"  {"group",-10} {"truth",6} {"found",6} {"match",6}   P      R      F");
            foreach (var score in DrumScore.Compare(truth, estimate, from, to))
                Console.WriteLine($"  {score.Group,-10} {score.Truth,6} {score.Estimated,6} {score.Matched,6}   {score.Precision:F2}   {score.Recall:F2}   {score.FMeasure:F2}");
        }
    }

    /// <summary>The sample fit against noise swept across the spectrum, printed as a table and saved as CSV.</summary>
    /// <summary>The synthetic benches' drum samples: the given files, or defaults on this machine.</summary>
    private static Dictionary<string, string> BenchSamples(string? kick, string? snare, string? hat)
    {
        const string osu = @"D:\Games\osu!\Songs\1074482 Paramore - Still Into You";
        const string hats = @"D:\Users\Mao\Documents\Splice\Samples\packs\Sharks - Color Bass Vol 1\Disciple_Samples_-_Sharks_-_Colour_Bass_Vol_1\one_shots\drums\cymbals\closed_hihats";
        var samples = new Dictionary<string, string>
        {
            ["kick"] = kick ?? Path.Combine(osu, "normal-hitnormal.wav"),
            ["snare"] = snare ?? Path.Combine(osu, "drum-hitclap.wav"),
            ["hat"] = hat ?? Path.Combine(hats, "DS_SCB_closed_hihat_one_shot_bag.wav"),
        };
        foreach (var (lane, file) in samples)
        {
            if (!File.Exists(file)) throw new FileNotFoundException($"Sample for {lane} not found; pass --{lane} <file>.", file);
            Console.WriteLine($"  {lane,-6} {file}");
        }
        return samples;
    }

    public static void BenchNoise(string? kick, string? snare, string? hat, string? csvPath)
    {
        var samples = BenchSamples(kick, snare, hat);

        var timer = Stopwatch.StartNew();
        var results = NoiseSweep.Run(samples, NoiseSweep.DefaultConditions(),
            progress: new SyncProgress<double>(p => Console.Write($"\r  {p:P0} of conditions done")));
        Console.WriteLine($"\r  {results.Count} conditions in {timer.Elapsed.TotalSeconds:F0} s                 ");

        var lanes = samples.Keys.ToList();
        Console.WriteLine();
        Console.WriteLine($"  {"noise",-16} {"vs drums",9} " + string.Join(" ", lanes.Select(l => $"{l,7}")));
        foreach (var r in results)
        {
            string level = double.IsNegativeInfinity(r.Condition.NoiseOverDrumsDb) ? "-" : $"{r.Condition.NoiseOverDrumsDb:+0;-0;0} dB";
            Console.WriteLine($"  {r.Condition.Name,-16} {level,9} " + string.Join(" ", lanes.Select(l => $"{r.FMeasure[l],7:F2}")));
        }

        csvPath ??= "noise-sweep.csv";
        File.WriteAllLines(csvPath, results.Select(r =>
                $"{r.Condition.Name},{r.Condition.LowHz:F0},{r.Condition.HighHz:F0},{r.Condition.NoiseOverDrumsDb}," +
                string.Join(",", lanes.Select(l => r.FMeasure[l].ToString("F3", System.Globalization.CultureInfo.InvariantCulture))))
            .Prepend("noise,low_hz,high_hz,noise_over_drums_db," + string.Join(",", lanes)));
        Console.WriteLine();
        Console.WriteLine($"  F-measure at 50 ms per lane; saved {Path.GetFullPath(csvPath)}");
    }

    private const string DecodeStage = "Decode audio";
    private const string WriteStage = "Write MIDI and audio";

    /// <param name="refinePath">A refine.json to use for every song; when null, the song's own
    /// <c>refine.json</c> in its output folder is used if present.</param>
    /// <param name="reuseStems">Load drums.wav and kit_*.wav from the song's output folder instead of separating again.</param>
    public static void Drums(string audioPath, RunSettings settings, DrumPipeline pipeline, string? refinePath = null, bool reuseStems = false)
    {
        string outDir = Paths.SongOutputFolder(settings.OutputRoot, audioPath);
        Directory.CreateDirectory(outDir);
        refinePath ??= Path.Combine(outDir, RefineFile.DefaultName);
        var refinement = File.Exists(refinePath) ? RefineFile.Load(refinePath) : null;
        string[] stages = [DecodeStage, .. DrumPipeline.Stages, WriteStage];

        var (mix, result, decodeSeconds, writeSeconds) = RunView.Track(Path.GetFileName(outDir), stages, report =>
        {
            var timer = Stopwatch.StartNew();
            report(DecodeStage, 0);
            var mix = AudioFile.Read(audioPath);
            double decodeSeconds = timer.Elapsed.TotalSeconds;
            report(DecodeStage, 1, $"{mix.DurationSeconds:F0} s at {mix.SampleRate} Hz");

            var stems = reuseStems ? LoadStems(outDir) : null;
            var result = pipeline.Run(mix, new SyncProgress<PipelineProgress>(p => report(p.Stage, p.Fraction, p.Detail)), refinement, stems);

            timer.Restart();
            var grid = result.Alignment.Grid;
            var files = new List<(string Name, Action Write)>
            {
                ("drums.mid", () => DrumMidiWriter.Write(Path.Combine(outDir, "drums.mid"), result.Hits, grid)),
                ("drums.wav", () => AudioFile.WriteWav(Path.Combine(outDir, "drums.wav"), result.DrumStem)),
                ("song_aligned_to_midi.wav", () => AudioFile.WriteWav(Path.Combine(outDir, "song_aligned_to_midi.wav"),
                    PadStart(mix, DrumMidiWriter.AudioOffsetSeconds(grid)))),
                ("preview_hits_over_song.wav", () => AudioFile.WriteWav(Path.Combine(outDir, "preview_hits_over_song.wav"),
                    DrumPreviewSynth.OverSong(mix, result.Hits))),
                ("beats_click.wav", () => AudioFile.WriteWav(Path.Combine(outDir, "beats_click.wav"), BeatStage.RenderClicks(mix, grid))),
            };
            files.AddRange(result.MemberDrumStems.Select(m => ($"drums_{m.Key}.wav",
                (Action)(() => AudioFile.WriteWav(Path.Combine(outDir, $"drums_{m.Key}.wav"), m.Value)))));
            files.AddRange(result.Kit.Names.Select(stem => ($"kit_{stem}.wav",
                (Action)(() => AudioFile.WriteWav(Path.Combine(outDir, $"kit_{stem}.wav"), result.Kit[stem])))));
            for (int i = 0; i < files.Count; i++)
            {
                report(WriteStage, (double)i / files.Count, files[i].Name);
                files[i].Write();
            }
            report(WriteStage, 1, $"{files.Count} files");
            return (mix, result, decodeSeconds, timer.Elapsed.TotalSeconds);
        });

        var grid = result.Alignment.Grid;
        double offset = DrumMidiWriter.AudioOffsetSeconds(grid);
        Console.WriteLine($"  Grid: {Describe(grid)}");
        Console.WriteLine($"  Grid check: {result.Alignment.Note}");
        Console.WriteLine("  Suggested sections: " + string.Join(", ", result.SuggestedSections.Items.Select(s => $"bars {s.FirstBar}-{s.LastBar}")));
        if (refinement is not { HasSamples: true })
            Console.WriteLine($"  Sample refinement: off (no samples in {refinePath})");
        else
            foreach (var r in result.Refinement)
                Console.WriteLine($"  Refined {r.Section} / {r.Lane}: {r.V1Hits} -> {r.RefinedHits} hits ({r.Templates} template(s), " +
                                  $"{r.SampleOnly} new from the sample, {r.Added} added, {r.Rejected} rejected, threshold {r.Threshold}, " +
                                  $"sample match {(r.SampleMatch is { } m ? m.ToString("0.000") : "n/a")}" +
                                  (r.SampleMatch < LaneRefiner.DefaultMinSampleMatch ? ": the sample does not sound like this lane's hits, so nothing new was added)" : ")"));

        var lanes = result.Hits.GroupBy(h => h.Lane).OrderBy(g => g.Key)
            .ToDictionary(g => g.Key.ToString(), g => new
            {
                hits = g.Count(),
                snapped = g.Count(h => h.SnappedTime is not null),
                offGrid = g.Count(h => h.Flag == "off-grid"),
                meanVelocity = Math.Round(g.Average(h => h.Velocity), 2),
            });
        Console.WriteLine("  Hits: " + string.Join(", ", lanes.Select(l => $"{l.Key} {l.Value.hits}")));

        var report = new Dictionary<string, object?>
        {
            ["audio"] = audioPath,
            ["durationSeconds"] = mix.DurationSeconds,
            ["device"] = settings.Device.ToString(),
            ["timings"] = result.Timings.Append(new StageTiming("decode", decodeSeconds)).Append(new StageTiming("write files", writeSeconds)),
            ["realTimeFactor"] = result.Timings.Sum(t => t.Seconds) / mix.DurationSeconds,
            ["grid"] = GridSummary(grid),
            ["refinement"] = result.Refinement,
            ["suggestedSections"] = result.SuggestedSections.Items,
            ["gridCheck"] = new { result.Alignment.OffsetSeconds, result.Alignment.Evidence, result.Alignment.Note },
            ["midiAudioOffsetSeconds"] = offset,
            ["lanes"] = lanes,
        };
        var reference = OsuTimingReference.FindFor(audioPath, mix.DurationSeconds);
        if (reference is not null)
            report["osuReference"] = ScoreAgainst(reference, result.Beats);

        File.WriteAllText(Path.Combine(outDir, "report.json"), JsonSerializer.Serialize(report, Json));
        File.WriteAllText(Path.Combine(outDir, "grid.json"), JsonSerializer.Serialize(new
        {
            grid.BeatsPerBar,
            grid.Origin,
            beatTimes = grid.BeatTimes,
            detectedBeats = result.Beats.Detected.Beats,
            detectedDownbeats = result.Beats.Detected.Downbeats,
        }, Json));
        File.WriteAllText(Path.Combine(outDir, "hits.json"), JsonSerializer.Serialize(result.Hits.Select(h => new
        {
            lane = h.Lane.ToString(),
            time = Math.Round(h.Time, 4),
            snapped = h.SnappedTime is null ? (double?)null : Math.Round(h.SnappedTime.Value, 4),
            velocity = Math.Round(h.Velocity, 3),
            confidence = Math.Round(h.Confidence, 3),
            h.Flag,
        }), Json));
        Console.WriteLine($"  Total {result.Timings.Sum(t => t.Seconds) + decodeSeconds + writeSeconds:F1} s for {mix.DurationSeconds:F0} s of audio. Output: {outDir}");
    }

    private static PrecomputedStems LoadStems(string outDir)
    {
        string drums = Path.Combine(outDir, "drums.wav");
        var kitFiles = Directory.GetFiles(outDir, "kit_*.wav");
        if (!File.Exists(drums) || kitFiles.Length == 0)
            throw new FileNotFoundException($"--reuse-stems needs drums.wav and kit_*.wav from an earlier run in {outDir}.");
        var kit = kitFiles.ToDictionary(f => Path.GetFileNameWithoutExtension(f)["kit_".Length..], AudioFile.Read);
        return new PrecomputedStems(AudioFile.Read(drums), new StemSet(kit));
    }

    private static AudioBuffer PadStart(AudioBuffer audio, double seconds)
    {
        int pad = (int)Math.Round(seconds * audio.SampleRate);
        var channels = audio.Channels.Select(ch =>
        {
            var padded = new float[pad + ch.Length];
            Array.Copy(ch, 0, padded, pad, ch.Length);
            return padded;
        }).ToArray();
        return new AudioBuffer(audio.SampleRate, channels);
    }

    private static Dictionary<string, BeatScore> ScoreAgainst(OsuTimingReference reference, BeatAnalysis beats)
    {
        // Only score inside the mapped span: maps often start after the intro.
        double from = reference.Beats[0] - 0.1, to = reference.Beats[^1] + 0.1;
        IReadOnlyList<double> Within(IEnumerable<double> times) => times.Where(t => t >= from && t <= to).ToList();

        var grid = beats.Grid;
        var gridDownbeats = grid.BeatTimes.Where((_, i) => i % grid.BeatsPerBar == 0);
        return new Dictionary<string, BeatScore>
        {
            ["detected"] = BeatScore.Compare(reference.Beats, Within(beats.Detected.Beats)),
            ["grid"] = BeatScore.Compare(reference.Beats, Within(grid.BeatTimes)),
            ["grid bars"] = BeatScore.Compare(reference.Downbeats, Within(gridDownbeats)),
        };
    }

    private static string Describe(BeatGrid grid)
    {
        var steady = grid.Segments.Where(s => s.Steady).ToList();
        string tempos = string.Join(", ", steady.OrderByDescending(s => s.BeatCount).Take(3).Select(s => $"{s.Bpm:F2} BPM x{s.BeatCount}"));
        return $"{grid.BeatsPerBar}/4, {grid.SteadyFraction:P0} steady, {steady.Count} steady segment(s) [{tempos}]";
    }

    private static object GridSummary(BeatGrid grid) => new
    {
        grid.BeatsPerBar,
        grid.Origin,
        beatCount = grid.BeatTimes.Count,
        grid.SteadyFraction,
        segments = grid.Segments.Select(s => new { s.FirstBeat, s.LastBeat, s.Bpm, s.Steady, s.MaxResidualMs }),
    };
}
