using NAudio.Wave;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// NAudio's AsioDevice as an output the engine drives like the WASAPI one: playback on two outputs,
/// at a chosen buffer size (null: the driver's preferred).
/// </summary>
internal sealed class AsioPlayer(AsioDevice device, int? bufferFrames) : IWavePlayer
{
    private bool _stopRequested;

    /// <summary>The buffer asked of the driver (null: its preferred one).</summary>
    public int? RequestedBuffer => bufferFrames;

    /// <summary>The driver asked the host to reset (it changed or refused its buffer). Raised on the driver's thread.</summary>
    public event Action? ResetRequested;

    /// <summary>The driver stopped by itself (no Stop was asked).</summary>
    public event Action? StoppedByDriver;

    private PlaybackState _state = PlaybackState.Stopped;
    private WaveFormat? _format;

    public AsioDevice Device => device;

    /// <summary>Frames between the mix and the speaker: the driver's output latency (one buffer and its own).</summary>
    public int LatencyFrames => device.OutputLatencySamples;

    public float Volume { get => 1; set { } }
    public PlaybackState PlaybackState => _state;
    public WaveFormat OutputWaveFormat => _format!;
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public void Init(IWaveProvider waveProvider)
    {
        _format = waveProvider.WaveFormat;
        device.InitPlayback(new AsioPlaybackOptions { Source = waveProvider, OutputChannels = [0, 1], BufferSize = bufferFrames });
        device.DriverResetRequest += (_, _) => ResetRequested?.Invoke();
        device.Stopped += (_, e) =>
        {
            _state = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(e.Exception));
            if (!_stopRequested) StoppedByDriver?.Invoke();
        };
    }

    public void Play() { device.Start(); _state = PlaybackState.Playing; }
    public void Stop() { _stopRequested = true; device.Stop(); _state = PlaybackState.Stopped; }
    public void Pause() => Stop();
    public void Dispose() => device.Dispose();
}
