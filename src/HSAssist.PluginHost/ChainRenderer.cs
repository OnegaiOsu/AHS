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

    private static (float[][] Audio, int Latency, bool Capped) Process(RenderDevice device, int rate, float[][] input, int block, RenderRules rules)
    {
        using var module = Vst3Module.Load(PluginScanner.Binary(device.Path));
        var cls = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == device.ClassId)
                  ?? throw new InvalidOperationException($"No plug-in {device.ClassId} in {Path.GetFileName(device.Path)}.");
        using var plugin = module.CreatePlugin(cls, rate, block);
        if (plugin.IsInstrument) throw new InvalidOperationException($"{cls.Name} is an instrument; a lane's chain takes effects (instruments come with V8).");
        if (device.State.Length > 0) plugin.LoadState(Convert.FromBase64String(device.State));
        foreach (var (id, value) in device.Parameters ?? [])
            if (plugin.Parameters.TryGetById(id, out var parameter) && parameter is not null) parameter.NormalizedValue = Math.Clamp(value, 0, 1);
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
