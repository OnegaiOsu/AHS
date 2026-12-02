using System.Diagnostics;
using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Evaluation;
using HSAssist.Core.Sounds;

namespace HSAssist.Cli;

public static partial class Commands
{
    public static void BenchSounds(string? kick, string? snare, string? hat)
    {
        var samples = BenchSamples(kick, snare, hat);
        var timer = Stopwatch.StartNew();
        var results = SoundBench.Run(samples);
        Console.WriteLine($"  {timer.Elapsed.TotalSeconds:F1} s");
        var lanes = samples.Keys.ToList();
        foreach (var condition in results.GroupBy(r => r.Condition))
        {
            var first = condition.First();
            Console.WriteLine();
            Console.WriteLine($"  {condition.Key}: {first.Events} drum events, {first.EventsFound:P0} got a clip, " +
                              $"{first.Clips} clips ({first.ExtraClips} with no drum event)");
            Console.WriteLine($"    {"cut",5} {"groups",7} {"3+ clips",9} {"purity",7} " + string.Join(" ", lanes.Select(l => $"{l,7}")));
            foreach (var r in condition)
                Console.WriteLine($"    {r.CutHeight,5:0.000} {r.Groups,7} {r.BigGroups,9} {r.Purity,7:P0} " +
                                  string.Join(" ", lanes.Select(l => $"{r.FMeasure[l],7:F2}")));
        }
        Console.WriteLine();
        Console.WriteLine("  F-measure per lane at 50 ms, after naming each group once by its most common sound.");
    }

    /// <summary>
    /// Groups a finished run's drum stem by sound and writes, per group, an audition WAV (its most
    /// typical clip, then up to 15 others spread across the song) and a summary in sounds/groups.json.
    /// v1's hits, when present, say which lanes each group overlaps.
    /// </summary>
    public static void Sounds(string folder, double? cut, string? library = null)
    {
        string stemPath = Path.Combine(folder, "drums.wav");
        if (!File.Exists(stemPath)) throw new FileNotFoundException("Run the drums command on the song first.", stemPath);
        var timer = Stopwatch.StartNew();
        var stem = AudioFile.Read(stemPath);
        var clips = ClipExtractor.Extract(stem);
        double extractSeconds = timer.Elapsed.TotalSeconds;
        var shapes = clips.Select(c => c.Shape).ToList();
        var tree = SoundTree.Build(shapes);
        double treeSeconds = timer.Elapsed.TotalSeconds - extractSeconds;
        List<SoundGroup> groups;
        int unsorted = 0;
        if (cut is { } fixedCut) groups = SoundGroups.FromTree(tree, shapes, fixedCut);
        else
        {
            var auto = SoundGroups.Auto(tree, shapes);
            groups = auto.Groups.ToList();
            unsorted = auto.Unsorted.Count;
            cut = auto.CutHeight;
        }

        var v1 = new List<(double Time, string Lane)>();
        string hitsPath = Path.Combine(folder, "hits.json");
        if (File.Exists(hitsPath))
            v1 = JsonDocument.Parse(File.ReadAllText(hitsPath)).RootElement.EnumerateArray()
                .Select(h => (h.GetProperty("time").GetDouble(), h.GetProperty("lane").GetString()!)).ToList();
        string LanesAt(double t)
        {
            var lanes = v1.Where(h => Math.Abs(h.Time - t) <= 0.030).Select(h => h.Lane).Distinct().Order().ToList();
            return lanes.Count == 0 ? "-" : string.Join("+", lanes);
        }

        string outDir = Path.Combine(folder, "sounds");
        if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"  {clips.Count} clips in {stem.DurationSeconds:F0} s of drums; cut {extractSeconds:F1} s, grouped {treeSeconds:F1} s; " +
                          $"{groups.Count} groups at cut {cut} ({groups.Count(g => g.Clips.Count >= 3)} with 3+ clips), {unsorted} clips unsorted");
        List<SampleShape>? samples = null;
        if (library is not null)
        {
            var indexTimer = Stopwatch.StartNew();
            var files = Directory.EnumerateFiles(library, "*.wav", SearchOption.AllDirectories).ToList();
            samples = SampleShapes.Index(files, cachePath: Path.Combine(Paths.FindRepositoryRoot(), "out", "sample_shapes.json"));
            Console.WriteLine($"  Library: {files.Count} WAVs, {samples.Count} one-shots up to 1 s, described in {indexTimer.Elapsed.TotalSeconds:F1} s");
        }
        var summary = new List<object>();
        int index = 0;
        foreach (var g in groups)
        {
            index++;
            var times = g.Clips.Select(i => clips[i].Time).Order().ToList();
            var v1Lanes = g.Clips.GroupBy(i => LanesAt(clips[i].Time)).OrderByDescending(x => x.Count())
                .Select(x => $"{x.Key} {100.0 * x.Count() / g.Clips.Count:0}%").Take(3).ToList();
            double level = g.Clips.Select(i => clips[i].LevelDb).Order().ElementAt(g.Clips.Count / 2);
            string file = $"group_{index:00}.wav";
            if (g.Clips.Count >= 3 || index <= 40)
                AudioFile.WriteWav(Path.Combine(outDir, file), Audition(stem, clips, g));
            summary.Add(new { group = index, clips = g.Clips.Count, spread = Math.Round(g.Spread, 3), medianLevelDb = Math.Round(level, 1),
                              first = Math.Round(times[0], 2), last = Math.Round(times[^1], 2), v1 = v1Lanes, audition = file,
                              times = times.Select(t => Math.Round(t, 3)) });
            if (index <= 30)
                Console.WriteLine($"  {index,3}: {g.Clips.Count,5} clips  spread {g.Spread:0.000}  level {level,6:F1} dB  " +
                                  $"{times[0],6:F1}-{times[^1],6:F1} s  v1: {string.Join(", ", v1Lanes)}");
            if (samples is not null && index <= 10)
            {
                var rankTimer = Stopwatch.StartNew();
                var ranked = SampleShapes.Rank(clips[g.Medoid].Shape, samples, 3);
                Console.WriteLine($"       closest samples ({rankTimer.Elapsed.TotalMilliseconds:F0} ms): " +
                                  string.Join(" | ", ranked.Select(r => $"{Path.GetFileNameWithoutExtension(r.Sample.Path)} {r.Distance:0.000}")));
            }
        }
        File.WriteAllText(Path.Combine(outDir, "groups.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  Auditions and groups.json in {outDir}");
    }

    /// <summary>The group's most typical clip, then up to 15 others spread over the song, each 0.3 s with a gap.</summary>
    private static AudioBuffer Audition(AudioBuffer stem, List<SoundClip> clips, SoundGroup group)
    {
        var others = group.Clips.Where(i => i != group.Medoid).OrderBy(i => clips[i].Time).ToList();
        var pick = new List<int> { group.Medoid };
        int take = Math.Min(15, others.Count);
        for (int k = 0; k < take; k++) pick.Add(others[(int)((long)k * others.Count / take)]);

        int clipLength = (int)(0.30 * stem.SampleRate), slot = (int)(0.45 * stem.SampleRate), fade = stem.SampleRate / 100;
        var output = new float[stem.ChannelCount][];
        for (int c = 0; c < output.Length; c++) output[c] = new float[slot * pick.Count];
        for (int p = 0; p < pick.Count; p++)
        {
            long start = Math.Max(0, (long)((clips[pick[p]].Time - 0.005) * stem.SampleRate));
            int length = (int)Math.Min(clipLength, stem.Length - start);
            if (length <= 0) continue;
            var region = stem.CopyRegion(start, length);
            for (int c = 0; c < output.Length; c++)
                for (int i = 0; i < length; i++)
                {
                    float gain = i >= length - fade ? (float)(length - i) / fade : 1;
                    output[c][p * slot + i] = region[c][i] * gain;
                }
        }
        return new AudioBuffer(stem.SampleRate, output);
    }
}
