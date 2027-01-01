using System.Diagnostics;
using AHS.Core.Effects;
using AHS.Plugins;
using NAudio.Vst3;
using NAudio.Wave;

namespace AHS.PluginHost;

/// <summary>
/// Offline rendering of a sample through a chain of effects. Each device is a fresh instance (a
/// plug-in that keeps state between renders, as Saturn 2 does, still renders the same sound the
/// same way), processed in kOffline mode over the whole sample plus its tail. The device's latency
/// is removed so the attack stays at the start of the file, as osu! needs.
/// </summary>
internal static class ChainRenderer
{
    /// <summary>Between two blocks of sound: ends the render when the app does not want it any more.</summary>
    private static void EndIf(Func<bool>? stopped) { if (stopped?.Invoke() == true) throw new OperationCanceledException("Stopped."); }

    /// <param name="stopped">Asked before each block: true ends the render, and no file is written.</param>
    public static RenderResult Render(RenderArgs args, Func<bool>? stopped = null)
    {
        var watch = Stopwatch.StartNew();
        var (rate, audio) = Read(args.Input);
        int inputFrames = audio[0].Length, latencyTrimmed = 0;
        double tailSeconds = 0;
        bool capped = false;
        var broken = new List<int>();
        for (int d = 0; d < args.Devices.Count; d++)
        {
            var device = args.Devices[d];
            var result = Process(device, rate, audio, args.BlockSize, args.Rules, args.Bpm > 0 ? args.Bpm : 120, Math.Max(1, args.BeatsPerBar), stopped);
            audio = result.Audio;
            latencyTrimmed += result.Latency;
            capped |= result.Capped;
            if (result.Broken) broken.Add(d);
        }
        tailSeconds = Math.Max(0, (audio[0].Length - inputFrames) / (double)rate);
        float peak = audio.Max(c => c.Length == 0 ? 0 : c.Max(Math.Abs));
        Write(args.Output, rate, audio);
        return new(audio[0].Length, rate, audio.Length, latencyTrimmed, tailSeconds, capped,
                   peak > 0 ? 20 * Math.Log10(peak) : -200, watch.Elapsed.TotalMilliseconds, broken.Count > 0 ? broken : null);
    }

    /// <summary>Silences a block of a plug-in's sound that is broken (<see cref="BrokenSound"/>), and says whether it was.</summary>
    /// <param name="keep">How many of its channels are used.</param>
    private static bool Silenced(Span<float> block, int channels, int keep)
    {
        for (int at = 0; at < block.Length; at += channels)
            for (int c = 0; c < keep; c++)
                if (BrokenSound.Is(block[at + c])) { block.Clear(); return true; }
        return false;
    }

    /// <summary>
    /// One note on an instrument, as a one-shot: a few silent blocks first (some synths set up on
    /// their first process calls), then the note from frame 0 of the result, held, released, and
    /// kept until the tail rules end it. The instrument's latency is removed.
    /// </summary>
    /// <param name="stopped">Asked before each block: true ends the render, and no file is written.</param>
    public static RenderResult RenderNote(RenderNoteArgs args, Func<bool>? stopped = null)
    {
        var watch = Stopwatch.StartNew();
        var d = args.Instrument;
        using var loaded = new LoadedPlugin(d.Path, d.ClassId, args.SampleRate, args.BlockSize, HostOptions.Offline);
        var plugin = loaded.Plugin;
        if (!plugin.IsInstrument) throw new InvalidOperationException($"{loaded.Class.Name} is not an instrument.");
        if (d.State.Length > 0) loaded.LoadState(d.State);
        using var rendering = Trail.Record.Do(HostStep.Render, loaded.Number);
        foreach (var (id, value) in d.Parameters ?? [])
            if (plugin.Parameters.TryGetById(id, out var parameter) && parameter is not null)
            {
                // The controller's value, and the processor's (queued into its first block, as live playback sends it):
                // some plug-ins (Serum) read only what the processor is sent.
                parameter.NormalizedValue = Math.Clamp(value, 0, 1);
                plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));
            }
        // The transport: standing at the note while the instrument warms up, then running from the note on (a
        // context set once froze it at 0 for the whole note, and Serum 2's tempo-synced LFOs stood still).
        double bpm = args.Bpm > 0 ? args.Bpm : 120;
        int beatsPerBar = Math.Max(1, args.BeatsPerBar);
        if (args.Musical) plugin.SetMusicalContext(ContextAt(0, args.SampleRate, bpm, args.PhaseBeats, beatsPerBar, playing: false));
        int block = args.BlockSize, inCh = Math.Max(1, plugin.InputChannelCount), outCh = Math.Max(1, plugin.OutputChannelCount);
        int keep = Math.Min(2, outCh), latency = (int)Math.Max(0, plugin.LatencySamples);
        var inBlock = new float[block * inCh];
        var outBlock = new float[block * outCh];
        plugin.ResetEventSchedule();
        foreach (var (id, value) in d.Parameters ?? []) plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));    // heard from the first block
        var warm = Stopwatch.StartNew();
        // Plug-ins glide to a new parameter value (Serum over a few hundred milliseconds): with automated
        // values the note waits until that glide is over, or it would sound part way.
        int settleBlocks = AHS.Plugins.RenderSettle.Blocks(d.Parameters?.Count > 0, args.SampleRate, block);
        for (int i = 0; i < Math.Max(args.WarmupBlocks, settleBlocks) || warm.ElapsedMilliseconds < args.WarmupMs; i++)
        {
            EndIf(stopped);
            loaded.Render(inBlock, outBlock, block);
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
        bool capped = false, broken = false;
        var ramps = args.Ramps ?? [];
        var sent = new double[ramps.Count];
        Array.Fill(sent, double.NaN);
        while (true)
        {
            EndIf(stopped);
            int pastEnd = position - (length + latency);
            if (pastEnd >= 0 && quiet >= hold) break;
            if (pastEnd >= cap) { capped = true; break; }
            if (args.Musical) plugin.SetMusicalContext(ContextAt(position, args.SampleRate, bpm, args.PhaseBeats, beatsPerBar, playing: true));
            // Automation during the note, as the block starts (the note's latency-free time).
            for (int r = 0; r < ramps.Count; r++)
            {
                double value = Math.Clamp(ramps[r].At(position / (double)args.SampleRate), 0, 1);
                if (value == sent[r]) continue;
                sent[r] = value;
                plugin.QueueProcessorParameter(ramps[r].Id, value);
            }
            loaded.Render(inBlock, outBlock, block);
            broken |= Silenced(outBlock, outCh, keep);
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
                   peak > 0 ? 20 * Math.Log10(peak) : -200, watch.Elapsed.TotalMilliseconds, broken ? [0] : null);
    }

    /// <summary>
    /// The transport at <paramref name="frame"/> frames after the sound starts: <paramref name="startBeats"/> beats into
    /// its bar, at <paramref name="bpm"/>. Placed some bars into the song, so a pre-roll or an LFO never sees a time before 0.
    /// </summary>
    internal static Vst3MusicalContext ContextAt(long frame, int rate, double bpm, double startBeats, int beatsPerBar, bool playing)
    {
        const int leadBars = 64;
        double beats = Math.Max(0, leadBars * beatsPerBar + startBeats + frame / (double)rate * bpm / 60);
        double bar = Math.Floor(beats / beatsPerBar + 1e-9) * beatsPerBar;
        long samples = (long)Math.Round(beats * 60 / bpm * rate);
        return new Vst3MusicalContext(playing, samples, beats, bar, bpm, beatsPerBar, 4);
    }

    private static (float[][] Audio, int Latency, bool Capped, bool Broken) Process(RenderDevice device, int rate, float[][] input, int block, RenderRules rules, double bpm, int beatsPerBar, Func<bool>? stopped)
    {
        using var loaded = new LoadedPlugin(device.Path, device.ClassId, rate, block, HostOptions.Offline);
        var (plugin, name) = (loaded.Plugin, loaded.Class.Name);
        if (plugin.IsInstrument) throw new InvalidOperationException($"{name} is an instrument. Put it on a MIDI track.");
        if (device.State.Length > 0) loaded.LoadState(device.State);
        using var rendering = Trail.Record.Do(HostStep.Render, loaded.Number);
        foreach (var (id, value) in device.Parameters ?? [])
            if (plugin.Parameters.TryGetById(id, out var parameter) && parameter is not null)
            {
                // The controller's value, and the processor's (queued into its first block, as live playback sends it):
                // some plug-ins (Serum) read only what the processor is sent.
                parameter.NormalizedValue = Math.Clamp(value, 0, 1);
                plugin.QueueProcessorParameter(id, Math.Clamp(value, 0, 1));
            }
        int inCh = plugin.InputChannelCount, outCh = plugin.OutputChannelCount;
        if (inCh == 0 || outCh == 0) throw new InvalidOperationException($"{name} has no audio {(inCh == 0 ? "input" : "output")}.");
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
        int warmBlocks = Math.Max(Math.Max(1, (int)(0.2 * rate / block)), AHS.Plugins.RenderSettle.Blocks(device.Parameters?.Count > 0, rate, block));
        // The song's tempo and time signature for tempo-synced effects: standing while the pre-roll runs, then running with the sound.
        plugin.SetMusicalContext(ContextAt(0, rate, bpm, 0, beatsPerBar, playing: false));
        for (int warm = 0; warm < warmBlocks; warm++)
        {
            EndIf(stopped);
            loaded.Render(inBlock, outBlock, block);
        }
        int quiet = 0, position = 0;
        bool capped = false, broken = false;
        // Automated parameters that move during the sound are sent as often as live playback sends them.
        var ramps = device.Ramps ?? [];
        var sent = new double[ramps.Count];
        Array.Fill(sent, double.NaN);
        if (ramps.Count > 0) block = Math.Min(block, Live.LiveMixer.Chunk);
        while (true)
        {
            EndIf(stopped);
            // Past the input and its latency: stop after a quiet hold, or at the cap.
            int pastEnd = position - (length + latency);
            if (pastEnd >= 0 && quiet >= hold) break;
            if (pastEnd >= cap) { capped = true; break; }
            plugin.SetMusicalContext(ContextAt(position, rate, bpm, 0, beatsPerBar, playing: true));
            for (int r = 0; r < ramps.Count; r++)
            {
                double value = Math.Clamp(ramps[r].At((position + block - 0.5) / rate), 0, 1);
                if (value == sent[r]) continue;
                sent[r] = value;
                plugin.QueueProcessorParameter(ramps[r].Id, value);
            }
            int n = block;
            Array.Clear(inBlock);
            for (int i = 0; i < n; i++)
            {
                int at = position + i;
                if (at >= length) break;
                // As ProcessStereo: a single input gets both sides.
                if (inCh == 1 && input.Length > 1) inBlock[i] = Vst3Plugin.Middle(input[0][at], input[1][at]);
                else for (int c = 0; c < inCh; c++) inBlock[i * inCh + c] = input[Math.Min(c, input.Length - 1)][at];
            }
            loaded.Render(inBlock.AsSpan(0, n * inCh), outBlock.AsSpan(0, n * outCh), n);
            broken |= Silenced(outBlock.AsSpan(0, n * outCh), outCh, keep);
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
        return (audio, latency, capped, broken);
    }

    /// <summary>How long each device's process() takes per block, as the live engine would call it.</summary>
    public static BenchmarkResult Benchmark(BenchmarkArgs args)
    {
        var timings = new List<DeviceTiming>();
        var random = new Random(1);
        foreach (var d in args.Devices)
        {
            using var loaded = new LoadedPlugin(d.Path, d.ClassId, args.SampleRate, args.BlockSize, HostOptions.Live);
            var plugin = loaded.Plugin;
            if (d.State.Length > 0) loaded.LoadState(d.State);
            using var running = Trail.Record.Do(HostStep.Render, loaded.Number);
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
                loaded.Render(input, output, block);
                times[b] = watch.Elapsed.TotalMicroseconds;
            }
            var warm = times.Skip(Math.Min(blocks / 10, 50)).OrderBy(t => t).ToArray();
            timings.Add(new(loaded.Class.Name ?? "", plugin.IsInstrument, warm.Average(), warm[(int)(warm.Length * 0.99)], warm[^1]));
        }
        return new(args.BlockSize * 1e6 / args.SampleRate, timings);
    }

    /// <summary>A whole WAV as one array per channel, read straight into arrays of its own size through one small shared buffer.</summary>
    internal static (int Rate, float[][] Audio) Read(string path)
    {
        using var file = new WaveFileReader(path);
        var reader = file.ToSampleProvider();
        int channels = reader.WaveFormat.Channels;
        var audio = new float[channels][];
        int size = (int)Math.Clamp(file.SampleCount, 0, int.MaxValue / 8);
        for (int c = 0; c < channels; c++) audio[c] = new float[size];
        var buffer = System.Buffers.ArrayPool<float>.Shared.Rent(4096 * channels);
        int frames = 0;
        try
        {
            int read;
            while ((read = reader.Read(buffer.AsSpan(0, 4096 * channels)) / channels) > 0)
            {
                // The header may promise less than there is.
                if (frames + read > size)
                {
                    size = Math.Max(frames + read, size * 2);
                    for (int c = 0; c < channels; c++) Array.Resize(ref audio[c], size);
                }
                for (int c = 0; c < channels; c++)
                {
                    var channel = audio[c];
                    for (int i = 0, at = c; i < read; i++, at += channels) channel[frames + i] = buffer[at];
                }
                frames += read;
            }
        }
        finally { System.Buffers.ArrayPool<float>.Shared.Return(buffer); }
        if (frames != size) for (int c = 0; c < channels; c++) Array.Resize(ref audio[c], frames);
        return (reader.WaveFormat.SampleRate, audio);
    }

    private static void Write(string path, int rate, float[][] audio)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, audio.Length));
        int channels = audio.Length, length = audio[0].Length;
        var block = new float[Math.Min(4096, Math.Max(1, length)) * channels];
        for (int start = 0; start < length; start += 4096)
        {
            int frames = Math.Min(4096, length - start);
            for (int c = 0; c < channels; c++)
                for (int i = 0, at = c; i < frames; i++, at += channels) block[at] = audio[c][start + i];
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(block.AsSpan(0, frames * channels)));
        }
    }
}
