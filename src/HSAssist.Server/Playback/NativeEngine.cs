using System.Diagnostics;
using HSAssist.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HSAssist.Server.Playback;

/// <summary>What the arrangement plays, as the UI's mixer has it: mode, loop, click, gains (already squared) and mutes.</summary>
public sealed record MixState(
    string Mode, double[]? Loop, bool Metronome,
    double Master, double Song, double Pattern,
    Dictionary<string, double> Stems, Dictionary<string, double> Lanes, List<string> MutedLanes,
    TrialRef? Trial);

/// <summary>A sample heard in place of a lane's own (the picker's live audition).</summary>
public sealed record TrialRef(string Lane, string Path);

/// <summary>One hit, ready to sound: when (engine frames), which lane, the sample and how it plays.</summary>
internal sealed record HitEvent(long Frame, int Lane, float[][] Data, int Start, int End, float Left, float Right, double Step);

/// <summary>Everything the audio thread needs for one play: audio at the engine's rate and the sorted hits.</summary>
internal sealed class Arrangement
{
    public required int Rate { get; init; }
    public float[][]? Song { get; init; }
    public Dictionary<string, float[][]> Stems { get; init; } = [];
    public HitEvent[] Hits { get; init; } = [];
    public string[] LaneNames { get; init; } = [];
    public (long Frame, bool Downbeat)[] Clicks { get; init; } = [];
    public long SongFrames => Song?[0].Length ?? 0;
}

/// <summary>
/// The arrangement's native playback: the song, the stems, every hit and the metronome mixed in C#
/// and played on WASAPI or ASIO (Settings), so the whole arrangement can sound through an audio
/// interface's own driver. It mirrors the browser engine: song and stems by position, hits as
/// voices with the lane's volume, pan and pitch automation and sample box, a peak limiter on the
/// mix, the master level after it. Positions are counted in output frames, so they are exact.
/// </summary>
public sealed class NativeEngine(PluginService plugins) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, float[][]> _cache = [];
    private IWavePlayer? _output;
    private Mixer? _mixer;
    private string? _outputKey;
    private Timer? _idle;

    public string? Error { get; private set; }
    public int Rate => _mixer?.Rate ?? 0;
    public string OutputName { get; private set; } = "";
    public int LatencyFrames { get; private set; }

    public object State()
    {
        var m = _mixer;
        return new
        {
            playing = m?.Playing == true,
            position = m is null ? 0 : m.PositionSeconds(LatencyFrames),
            now = m?.Now,
            nowTag = m?.NowTag,
            output = new { name = OutputName, rate = Rate, latencyMs = Rate > 0 ? LatencyFrames * 1000.0 / Rate : 0 },
            error = Error,
        };
    }

    /// <summary>Opens the output chosen in Settings (again when the choice changed).</summary>
    private Mixer Output(AppSettings settings)
    {
        string key = $"{settings.AudioDriver}|{settings.AudioDevice}|{settings.AudioLatencyMs}";
        _idle?.Dispose();
        _idle = null;
        if (_output is not null && _mixer is not null && key == _outputKey && _output.PlaybackState == PlaybackState.Playing) return _mixer;
        CloseOutput();
        Error = null;
        int rate;
        if (settings.AudioDriver == "asio")
        {
            var names = AsioOut.GetDriverNames();
            if (names.Length == 0) throw new InvalidOperationException("No ASIO driver is installed.");
            string name = names.FirstOrDefault(n => n == settings.AudioDevice) ?? names[0];
            var asio = new AsioOut(name);
            rate = asio.IsSampleRateSupported(48000) ? 48000 : 44100;
            _mixer = new Mixer(rate);
            asio.Init(_mixer);
            LatencyFrames = asio.PlaybackLatency;
            OutputName = $"ASIO: {name}";
            _output = asio;
        }
        else
        {
            using var devices = new MMDeviceEnumerator();
            var device = string.IsNullOrEmpty(settings.AudioDevice) ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == settings.AudioDevice)
                  ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            bool exclusive = settings.AudioDriver == "wasapi-exclusive";
            rate = device.AudioClient.MixFormat.SampleRate;
            var wasapi = new WasapiOut(device, exclusive ? AudioClientShareMode.Exclusive : AudioClientShareMode.Shared, true, settings.AudioLatencyMs);
            _mixer = new Mixer(rate);
            wasapi.Init(_mixer);
            LatencyFrames = (int)(settings.AudioLatencyMs / 1000.0 * rate);
            OutputName = $"WASAPI{(exclusive ? " exclusive" : "")}: {device.FriendlyName}";
            _output = wasapi;
        }
        _output.PlaybackStopped += (_, e) => { if (e.Exception is not null) Error = e.Exception.Message; };
        _output.Play();
        _outputKey = key;
        return _mixer;
    }

    private void CloseOutput()
    {
        try { _output?.Stop(); } catch (Exception) { /* already stopped */ }
        _output?.Dispose();
        _output = null;
        _mixer = null;
        _outputKey = null;
    }

    /// <summary>Lets the device go a while after the last sound, so other programs can use it.</summary>
    private void ReleaseLater()
    {
        _idle?.Dispose();
        _idle = new Timer(_ => { lock (_gate) { if (_mixer is { Busy: false }) CloseOutput(); } }, null, TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan);
    }

    public void Play(ProjectSession p, double from, MixState mix)
    {
        lock (_gate)
        {
            var mixer = Output(AppSettings.Load());
            mixer.StopAll();
            var arrangement = Build(p, mix, mixer.Rate);
            mixer.SetMix(mix, arrangement);
            mixer.Start(arrangement, from, mix);
        }
    }

    /// <summary>Levels, mutes and loop while playing. A changed trial sample rebuilds the hits in place.</summary>
    public void SetMix(ProjectSession? p, MixState mix)
    {
        lock (_gate)
        {
            if (_mixer is not { } mixer) return;
            Arrangement? rebuilt = null;
            if (p is not null && mixer.Playing && mixer.Mix?.Trial != mix.Trial) rebuilt = Build(p, mix, mixer.Rate);
            mixer.SetMix(mix, rebuilt);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _mixer?.StopAll();
            if (_mixer is not null) ReleaseLater();
        }
    }

    /// <summary>One sample once (a preview), through its sample box when given.</summary>
    public void Preview(string path, double startMs, double endMs, double gainDb, string tag)
    {
        lock (_gate)
        {
            var mixer = Output(AppSettings.Load());
            mixer.StopAll();
            var data = Load(path, mixer.Rate);
            var (start, end) = Box(data, mixer.Rate, startMs, endMs);
            float gain = (float)Math.Pow(10, gainDb / 20);
            mixer.OneShots([new Mixer.Voice(data, start, end, gain, gain, 1, -1, 0, Direct: true)], "sample", tag);
        }
        ReleaseLater();
    }

    /// <summary>Short cuts of the drum stem one after another (a sound group's audition).</summary>
    public void PlayClips(ProjectSession p, double[] times, double length, double gap, string tag)
    {
        lock (_gate)
        {
            var mixer = Output(AppSettings.Load());
            mixer.StopAll();
            if (p.PlaybackAudio("drums") is not { } drums) return;
            var data = Load(drums.Path, mixer.Rate, (float)drums.Gain);
            int rate = mixer.Rate, len = (int)(length * rate), delay = (int)(0.05 * rate);
            var voices = new List<Mixer.Voice>();
            foreach (double t in times)
            {
                int start = Math.Max(0, (int)((t - 0.005) * rate));
                voices.Add(new Mixer.Voice(data, start, Math.Min(data[0].Length, start + len), 1, 1, 1, -1, delay, Direct: true, FadeFrames: rate / 100));
                delay += len + (int)(gap * rate);
            }
            mixer.OneShots(voices, "clips", tag);
        }
        ReleaseLater();
    }

    private static (int Start, int End) Box(float[][] data, int rate, double startMs, double endMs)
    {
        int length = data[0].Length;
        int start = Math.Clamp((int)(startMs / 1000 * rate), 0, Math.Max(0, length - 1));
        int end = endMs > 0 ? Math.Clamp((int)(endMs / 1000 * rate), start + 1, length) : length;
        return (start, end);
    }

    /// <summary>
    /// The play's audio and hits. A hit takes its lane's automation at its time (volume on osu!'s
    /// curve, pan as a balance, pitch as speed), its sample box, and 0.25 + 0.75 x velocity, as the
    /// browser engine plays it.
    /// </summary>
    private Arrangement Build(ProjectSession p, MixState mix, int rate)
    {
        var watch = Stopwatch.StartNew();
        float[][]? song = null;
        if (mix.Mode != "pattern" && p.PlaybackAudio(mix.Mode == "replaced" ? "nodrums" : "song") is { } s) song = Load(s.Path, rate, (float)s.Gain);
        var stems = new Dictionary<string, float[][]>();
        // Every stem the UI sends is unmuted (its gain may be 0 while another channel is soloed).
        foreach (var name in mix.Stems.Keys)
            if (p.PlaybackAudio(name) is { } stem) stems[name] = Load(stem.Path, rate, (float)stem.Gain);

        var hits = new List<HitEvent>();
        var lanes = new List<string>();
        if (mix.Mode != "original")
        {
            var automation = HSAssist.Core.Automation.AutomationFile.Load(Path.Combine(p.OutDir, HSAssist.Core.Automation.AutomationFile.DefaultName));
            var clips = ClipEndpoints.Load(p);
            var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
            // Instrument lanes play their rendered note (rendered now if it is not yet).
            var noteFiles = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            string? NoteOf(string id) => noteFiles.TryGetValue(id, out var n) ? n : noteFiles[id] = ChainEndpoints.NoteFile(p, plugins, id, render: true);
            List<HSAssist.Core.Drums.DrumHit> all;
            try { all = [.. p.Hits]; }
            catch (InvalidOperationException) { all = [.. p.Hits]; }     // changed while copying: once more
            foreach (var hit in all)
            {
                if (hit.Silent) continue;
                string lane = hit.Instrument ?? HSAssist.Core.Refinement.SampleRefinement.SampleLaneOf(hit.Lane);
                if (mix.MutedLanes.Contains(lane)) continue;
                int laneIndex = lanes.IndexOf(lane);
                if (laneIndex < 0) { lanes.Add(lane); laneIndex = lanes.Count - 1; }
                bool trial = mix.Trial?.Lane == lane;
                var files = trial ? [mix.Trial!.Path] : NoteOf(lane) is { } note ? [note] : HSAssist.Core.Refinement.MixRenderer.SamplesFor(hit, lane, FilesOf);
                var values = automation.At(lane, hit.OutputTime);
                float velocity = (float)(0.25 + 0.75 * hit.Velocity) * (float)(0.995 * Math.Pow(values.Volume / 100, 1.5) + 0.005);
                float left = (float)Math.Min(1, 1 - values.Pan), right = (float)Math.Min(1, 1 + values.Pan);
                double step = Math.Pow(2, values.Pitch / 12);
                var box = trial ? null : clips.GetValueOrDefault(lane);
                foreach (string file in files)
                {
                    float[][] data;
                    try { data = Load(file, rate); }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { continue; }
                    var (start, end) = box is null ? (0, data[0].Length) : Box(data, rate, box.StartMs, box.EndMs);
                    float g = velocity * (box is null ? 1 : (float)Math.Pow(10, box.GainDb / 20));
                    hits.Add(new((long)Math.Round(hit.OutputTime * rate), laneIndex, data, start, end, g * left, g * right, step));
                }
            }
        }
        var beats = p.Grid.BeatTimes;
        int perBar = Math.Max(1, p.Grid.BeatsPerBar);
        var clicks = beats.Select((t, i) => ((long)Math.Round(t * rate), i % perBar == 0)).ToArray();
        Debug.WriteLine($"Native arrangement built in {watch.ElapsedMilliseconds} ms ({hits.Count} hits).");
        return new Arrangement
        {
            Rate = rate, Song = song, Stems = stems,
            Hits = [.. hits.OrderBy(h => h.Frame)], LaneNames = [.. lanes], Clicks = clicks,
        };
    }

    /// <summary>A file as stereo float at the engine's rate (cached by path, size and time).</summary>
    private float[][] Load(string path, int rate, float gain = 1)
    {
        var info = new FileInfo(path);
        string key = $"{path}|{rate}|{gain}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        lock (_cache)
            if (_cache.TryGetValue(key, out var hit)) return hit;
        var audio = AudioFile.Read(path);
        if (audio.SampleRate != rate) audio = Resampler.Resample(audio, rate);
        var stereo = audio.ToStereo();
        var data = new[] { stereo.Channels[0], stereo.Channels[1] };
        if (Math.Abs(gain - 1) > 1e-9)
            foreach (var c in data) for (int i = 0; i < c.Length; i++) c[i] *= gain;
        lock (_cache)
        {
            if (_cache.Count > 400) _cache.Clear();
            _cache[key] = data;
        }
        return data;
    }

    /// <summary>The outputs Settings offers: WASAPI endpoints (and the default) and ASIO drivers.</summary>
    public static object Devices()
    {
        using var devices = new MMDeviceEnumerator();
        var wasapi = devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => d.FriendlyName).ToList();
        string fallback = "";
        try { fallback = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName; }
        catch (System.Runtime.InteropServices.COMException) { /* no output at all */ }
        string[] asio;
        try { asio = AsioOut.GetDriverNames(); }
        catch (Exception e) when (e is not OutOfMemoryException) { asio = []; }
        return new { wasapi, asio, defaultWasapi = fallback };
    }

    public void Dispose()
    {
        lock (_gate) { _idle?.Dispose(); CloseOutput(); }
    }
}
