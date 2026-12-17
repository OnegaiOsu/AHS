using System.Diagnostics;
using HSAssist.Plugins;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost;

/// <summary>
/// Offline rendering of a sample through a chain of effects. Each device is a fresh instance (a
/// plug-in that keeps state between renders, as Saturn 2 does, still renders the same sound the
/// same way), processed in kOffline mode over the whole sample plus its tail. The device's latency
/// is removed so the attack stays at the start of the file, as osu! needs.
/// </summary>
internal static class ChainRenderer
{
    public static RenderResult Render(RenderArgs args)
    {
        var watch = Stopwatch.StartNew();
        var (rate, audio) = Read(args.Input);
        int inputFrames = audio[0].Length, latencyTrimmed = 0;
        double tailSeconds = 0;
        bool capped = false;
        foreach (var device in args.Devices)
        {
            var result = Process(device, rate, audio, args.BlockSize, args.Rules);
            audio = result.Audio;
            latencyTrimmed += result.Latency;
            capped |= result.Capped;
        }
        tailSeconds = Math.Max(0, (audio[0].Length - inputFrames) / (double)rate);
        float peak = audio.Max(c => c.Length == 0 ? 0 : c.Max(Math.Abs));
        Write(args.Output, rate, audio);
        return new(audio[0].Length, rate, audio.Length, latencyTrimmed, tailSeconds, capped,
                   peak > 0 ? 20 * Math.Log10(peak) : -200, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// One note on an instrument, as a one-shot: a few silent blocks first (some synths set up on
    /// their first process calls), then the note from frame 0 of the result, held, released, and
    /// kept until the tail rules end it. The instrument's latency is removed.
    /// </summary>
    public static RenderResult RenderNote(RenderNoteArgs args)
    {
        var watch = Stopwatch.StartNew();
        var d = args.Instrument;
        using var module = Vst3Module.Load(PluginScanner.Binary(d.Path));
        var cls = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == d.ClassId)
                  ?? throw new InvalidOperationException($"No plug-in {d.ClassId} in {Path.GetFileName(d.Path)}.");
        using var plugin = module.CreatePlugin(cls, args.SampleRate, args.BlockSize, HostOptions.Offline);
        BusPatch.Apply(plugin);
        if (!plugin.IsInstrument) throw new InvalidOperationException($"{cls.Name} is not an instrument.");
        if (d.State.Length > 0) plugin.LoadState(Convert.FromBase64String(d.State));
        foreach (var (id, value) in d.Parameters ?? [])
            if (plugin.Parameters.TryGetById(id, out var parameter) && parameter is not null)
            {
                // The controller's value, and the processor's (queued into its first block, as live playback sends it):
                // some plug-ins (Serum) read only what the processor is sent.
                parameter.NormalizedValue = Math.Clamp(value, 0, 1);
                plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));
            }
        if (args.Musical)
        {
            var context = new Vst3MusicalContext(true, 0, 0, 0, args.Bpm, 4, 4);
            plugin.SetMusicalContext(in context);
        }
        int block = args.BlockSize, inCh = Math.Max(1, plugin.InputChannelCount), outCh = Math.Max(1, plugin.OutputChannelCount);
        int keep = Math.Min(2, outCh), latency = (int)Math.Max(0, plugin.LatencySamples);
        var inBlock = new float[block * inCh];
        var outBlock = new float[block * outCh];
        plugin.ResetEventSchedule();
        foreach (var (id, value) in d.Parameters ?? []) plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));    // heard from the first block
        var warm = Stopwatch.StartNew();
        // Plug-ins glide to a new parameter value (Serum over a few hundred milliseconds): with automated
        // values the note waits until that glide is over, or it would sound part way.
        int settleBlocks = HSAssist.Plugins.RenderSettle.Blocks(d.Parameters?.Count > 0, args.SampleRate, block);
        for (int i = 0; i < Math.Max(args.WarmupBlocks, settleBlocks) || warm.ElapsedMilliseconds < args.WarmupMs; i++)
        {
            plugin.Process(inBlock, outBlock, block);
            if (i >= args.WarmupBlocks) Thread.Sleep(5);      // real time passes for background loading
        }
        plugin.ResetEventSchedule();
        int length = Math.Max(1, (int)(args.LengthSeconds * args.SampleRate));
        plugin.ScheduleNoteOn(0, Math.Clamp(args.Note, 0, 127), (float)Math.Clamp(args.Velocity, 0.01, 1), 0);
        plugin.ScheduleNoteOff(length, Math.Clamp(args.Note, 0, 127), 0f, 0);
        float threshold = (float)Math.Pow(10, args.Rules.ThresholdDb / 20);
        int hold = (int)(args.Rules.HoldMs / 1000 * args.SampleRate), cap = (int)(args.Rules.CapSeconds * args.SampleRate);
        var output = Enumerable.Range(0, keep).Select(_ => new List<float>(length + args.SampleRate)).ToArray();
        int position = 0, quiet = 0;
        bool capped = false;
        while (true)
        {
            int pastEnd = position - (length + latency);
            if (pastEnd >= 0 && quiet >= hold) break;
            if (pastEnd >= cap) { capped = true; break; }
            plugin.Process(inBlock, outBlock, block);
            for (int i = 0; i < block; i++)
            {
                float loudest = 0;
                for (int c = 0; c < keep; c++) { float v = outBlock[i * outCh + c]; output[c].Add(v); loudest = Math.Max(loudest, Math.Abs(v)); }
                bool after = position + i >= length + latency;
                quiet = after ? (loudest < threshold ? quiet + 1 : 0) : 0;
            }
            position += block;
        }
        int end = Math.Max(Math.Min(output[0].Count, length + latency), output[0].Count - quiet);
        var audio = output.Select(c => c.Skip(latency).Take(Math.Max(1, end - latency)).ToArray()).ToArray();
        float peak = audio.Max(c => c.Length == 0 ? 0 : c.Max(Math.Abs));
        Write(args.Output, args.SampleRate, audio);
        return new(audio[0].Length, args.SampleRate, audio.Length, latency, Math.Max(0, (audio[0].Length - length) / (double)args.SampleRate), capped,
                   peak > 0 ? 20 * Math.Log10(peak) : -200, watch.Elapsed.TotalMilliseconds);
    }

    private static (float[][] Audio, int Latency, bool Capped) Process(RenderDevice device, int rate, float[][] input, int block, RenderRules rules)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(device.Path));
        var cls = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == device.ClassId)
                  ?? throw new InvalidOperationException($"No plug-in {device.ClassId} in {Path.GetFileName(device.Path)}.");
        using var plugin = module.CreatePlugin(cls, rate, block, HostOptions.Offline);
        BusPatch.Apply(plugin);
        if (plugin.IsInstrument) throw new InvalidOperationException($"{cls.Name} is an instrument; a lane's chain takes effects (instruments come with V8).");
        if (device.State.Length > 0) plugin.LoadState(Convert.FromBase64String(device.State));
        foreach (var (id, value) in device.Parameters ?? [])
            if (plugin.Parameters.TryGetById(id, out var parameter) && parameter is not null)
            {
                // The controller's value, and the processor's (queued into its first block, as live playback sends it):
                // some plug-ins (Serum) read only what the processor is sent.
                parameter.NormalizedValue = Math.Clamp(value, 0, 1);
                plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));
            }
        int inCh = plugin.InputChannelCount, outCh = plugin.OutputChannelCount;
        if (inCh == 0 || outCh == 0) throw new InvalidOperationException($"{cls.Name} has no audio {(inCh == 0 ? "input" : "output")}.");
        int latency = (int)Math.Max(0, plugin.LatencySamples);
        int length = input[0].Length;
        float threshold = (float)Math.Pow(10, rules.ThresholdDb / 20);
        int hold = (int)(rules.HoldMs / 1000 * rate), cap = (int)(rules.CapSeconds * rate);
        int keep = Math.Min(2, outCh);
        var output = Enumerable.Range(0, keep).Select(_ => new List<float>(length + latency + rate)).ToArray();
        var inBlock = new float[block * inCh];
        var outBlock = new float[block * outCh];
        // Silence first (about 0.2 s): many plug-ins glide their settings in from the start of
        // processing (smoothing), so a hit at frame 0 of a fresh instance would come out quieter than
        // the same hit in a running one. The pre-roll is discarded.
        // Silence first: 0.2 s, or long enough for automated values to finish gliding (as for notes).
        int warmBlocks = Math.Max(Math.Max(1, (int)(0.2 * rate / block)), HSAssist.Plugins.RenderSettle.Blocks(device.Parameters?.Count > 0, rate, block));
        for (int warm = 0; warm < warmBlocks; warm++) plugin.Process(inBlock, outBlock, block);
        int quiet = 0, position = 0;
        bool capped = false;
        while (true)
        {
            // Past the input and its latency: stop after a quiet hold, or at the cap.
            int pastEnd = position - (length + latency);
            if (pastEnd >= 0 && quiet >= hold) break;
            if (pastEnd >= cap) { capped = true; break; }
            int n = block;
            Array.Clear(inBlock);
            for (int i = 0; i < n; i++)
            {
                int at = position + i;
                if (at >= length) break;
                for (int c = 0; c < inCh; c++) inBlock[i * inCh + c] = input[Math.Min(c, input.Length - 1)][at];
            }
            plugin.Process(inBlock.AsSpan(0, n * inCh), outBlock.AsSpan(0, n * outCh), n);
            for (int i = 0; i < n; i++)
            {
                float loudest = 0;
                for (int c = 0; c < keep; c++)
                {
                    float v = outBlock[i * outCh + c];
                    output[c].Add(v);
                    loudest = Math.Max(loudest, Math.Abs(v));
                }
                quiet = position + i >= length + latency && loudest < threshold ? quiet + 1 : (position + i >= length + latency ? 0 : quiet);
            }
            position += n;
        }
        // Drop the latency from the front and the quiet run from the end (never into the sample itself).
        int end = Math.Max(Math.Min(output[0].Count, length + latency), output[0].Count - quiet);
        var audio = output.Select(c => c.Skip(latency).Take(Math.Max(1, end - latency)).ToArray()).ToArray();
        return (audio, latency, capped);
    }

    /// <summary>How long each device's process() takes per block, as the live engine would call it.</summary>
    public static BenchmarkResult Benchmark(BenchmarkArgs args)
    {
        var timings = new List<DeviceTiming>();
        var random = new Random(1);
        foreach (var d in args.Devices)
        {
            using var module = Vst3Module.Load(PluginScanner.Binary(d.Path));
            var cls = module.GetClasses().First(c => c.IsAudioModule && c.ClassId.ToString() == d.ClassId);
            using var plugin = module.CreatePlugin(cls, args.SampleRate, args.BlockSize, HostOptions.Live);
            BusPatch.Apply(plugin);
            if (d.State.Length > 0) plugin.LoadState(Convert.FromBase64String(d.State));
            int block = args.BlockSize, inCh = Math.Max(1, plugin.InputChannelCount), outCh = Math.Max(1, plugin.OutputChannelCount);
            var input = new float[block * inCh];
            var output = new float[block * outCh];
            int blocks = (int)(args.Seconds * args.SampleRate / block), every = (int)(0.25 * args.SampleRate);
            if (plugin.IsInstrument)
            {
                plugin.ResetEventSchedule();
                for (long t = 0; t < (long)blocks * block; t += every)
                {
                    plugin.ScheduleNoteOn(t, 48 + (int)(t / every % 24), 0.8f, 0);
                    plugin.ScheduleNoteOff(t + every / 2, 48 + (int)(t / every % 24), 0f, 0);
                }
            }
            var times = new double[blocks];
            var watch = new Stopwatch();
            for (int b = 0; b < blocks; b++)
            {
                if (!plugin.IsInstrument)
                    for (int i = 0; i < input.Length; i++) input[i] = (float)(random.NextDouble() * 0.2 - 0.1);
                watch.Restart();
                plugin.Process(input, output, block);
                times[b] = watch.Elapsed.TotalMicroseconds;
            }
            var warm = times.Skip(Math.Min(blocks / 10, 50)).OrderBy(t => t).ToArray();
            timings.Add(new(cls.Name ?? "", plugin.IsInstrument, warm.Average(), warm[(int)(warm.Length * 0.99)], warm[^1]));
        }
        return new(args.BlockSize * 1e6 / args.SampleRate, timings);
    }

    internal static (int Rate, float[][] Audio) Read(string path)
    {
        using var file = new WaveFileReader(path);
        var reader = file.ToSampleProvider();
        int channels = reader.WaveFormat.Channels;
        var all = new List<float>();
        var buffer = new float[reader.WaveFormat.SampleRate * channels];
        int read;
        while ((read = reader.Read(buffer.AsSpan())) > 0) all.AddRange(buffer.AsSpan(0, read));
        int frames = all.Count / channels;
        var audio = Enumerable.Range(0, channels).Select(c =>
        {
            var ch = new float[frames];
            for (int i = 0; i < frames; i++) ch[i] = all[i * channels + c];
            return ch;
        }).ToArray();
        return (reader.WaveFormat.SampleRate, audio);
    }

    private static void Write(string path, int rate, float[][] audio)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, audio.Length));
        var frame = new float[audio.Length];
        for (int i = 0; i < audio[0].Length; i++)
        {
            for (int c = 0; c < audio.Length; c++) frame[c] = audio[c][i];
            writer.WriteSamples(frame, 0, frame.Length);
        }
    }
}
