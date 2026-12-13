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

    private const string DecodeStage = "Decode audio";
    private const string WriteStage = "Write MIDI and audio";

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
