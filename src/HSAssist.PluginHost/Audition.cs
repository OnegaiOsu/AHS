using HSAssist.Plugins;
using NAudio.CoreAudioApi;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost;

/// <summary>
/// Plays a sample through an open editor's live instance, so a knob turned in the editor is heard on
/// the next play. The output is WASAPI (shared or exclusive) or ASIO, as chosen in Settings; the
/// plug-in is processed on the output's audio thread.
/// </summary>
internal sealed class Audition : IDisposable
{
    private readonly IWavePlayer _output;

    public bool Playing => _output.PlaybackState == PlaybackState.Playing;

    public Audition(Vst3Plugin plugin, string sample, AudioOutputChoice choice)
    {
        var (rate, audio) = ChainRenderer.Read(sample);
        if (rate != (int)plugin.SampleRate)
            throw new InvalidOperationException($"The sample is {rate} Hz; the editor runs at {plugin.SampleRate} Hz.");
        var source = new BufferSource(rate, Math.Max(1, plugin.InputChannelCount), audio);
        var effect = new Vst3EffectSampleProvider(source, plugin) { RenderTail = true, MaxTailDuration = TimeSpan.FromSeconds(5), CompensateLatency = true };
        _output = Open(choice);
        try
        {
            _output.Init(effect.WaveFormat.Channels == 1 ? effect.ToStereo() : effect);
            _output.Play();
        }
        catch
        {
            _output.Dispose();
            throw;
        }
    }

    private static IWavePlayer Open(AudioOutputChoice choice)
    {
        if (choice.Driver == "asio")
        {
            var names = AsioOut.GetDriverNames();
            if (names.Length == 0) throw new InvalidOperationException("No ASIO driver is installed.");
            string name = names.FirstOrDefault(n => n == choice.Device) ?? names[0];
            return new AsioOut(name);
        }
        using var devices = new MMDeviceEnumerator();
        var device = string.IsNullOrEmpty(choice.Device) ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == choice.Device)
              ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var builder = new WasapiPlayerBuilder().WithDevice(device).WithEventSync().WithLatency(Math.Clamp(choice.LatencyMs, 3, 200))
            .WithMmcssThreadPriority("Pro Audio");
        builder = choice.Driver == "wasapi-exclusive" ? builder.WithExclusiveMode() : builder.WithSharedMode().WithLowLatency(true);
        return builder.Build();
    }

    public static AudioDevicesResult Devices()
    {
        using var devices = new MMDeviceEnumerator();
        var wasapi = devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => d.FriendlyName).ToList();
        string fallback = devices.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var d) && d is not null ? d.FriendlyName : "";
        string[] asio;
        try { asio = AsioOut.GetDriverNames(); }
        catch (Exception) { asio = []; }
        return new(wasapi, [.. asio], fallback);
    }

    public void Dispose()
    {
        try { _output.Stop(); } catch (Exception) { /* already stopped */ }
        _output.Dispose();
    }

    /// <summary>The sample once, at the plug-in's input channel count (mono spread to every channel).</summary>
    private sealed class BufferSource(int rate, int channels, float[][] audio) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);

        public int Read(Span<float> buffer)
        {
            int frames = Math.Min(buffer.Length / channels, audio[0].Length - _position);
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < channels; c++)
                    buffer[i * channels + c] = audio[Math.Min(c, audio.Length - 1)][_position + i];
            _position += frames;
            return frames * channels;
        }
    }
}
