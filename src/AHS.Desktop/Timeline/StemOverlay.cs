using Avalonia.Threading;
using AHS.Core.Audio;
using AHS.Server;

namespace AHS.Desktop.Timeline;

/// <summary>
/// The waveforms behind the arrangement: each lane draws the stem it is heard in (see <see cref="StemMap"/>)
/// faintly behind its hits and clips, and the Song and stem rows draw theirs. A waveform's peaks come from the
/// song's peak cache (<see cref="StemPeaks"/>), built or loaded on a worker thread the first time it is asked for;
/// asking only starts that and answers null until it is ready, so drawing never waits. Shown or hidden with G.
/// </summary>
public sealed class StemOverlay(Studio studio, Action changed)
{
    private readonly Dictionary<string, (PeakPyramid? Peaks, Waveform? Plain, Waveform? Normalised)> _sources = new(StringComparer.OrdinalIgnoreCase);
    private ProjectSession? _project;
    private int _generation;

    /// <summary>The waveforms behind the lanes are shown (G).</summary>
    public bool Shown { get => _shown; set { if (_shown == value) return; _shown = value; Version++; } }
    private bool _shown = true;
    /// <summary>Changes whenever a waveform arrives or the project changes: a lane's drawing is made again with it.</summary>
    public int Version { get; private set; }
    /// <summary>What the last loads cost: (source, from the cache, ms, bytes), newest last (the unattended check).</summary>
    public List<(string Source, bool Cached, double Ms, long Bytes)> Loads { get; } = [];

    /// <summary>A project opened (or closed): the waveforms of the last one go.</summary>
    public void Reset(ProjectSession? project)
    {
        if (ReferenceEquals(project, _project)) return;
        _project = project;
        _generation++;
        foreach (var (_, plain, normalised) in _sources.Values) { plain?.Dispose(); normalised?.Dispose(); }
        _sources.Clear();
        Version++;
    }

    /// <summary>The audio a lane (a sample lane or a MIDI track, by its row key) is drawn over.</summary>
    public string SourceOf(string lane)
    {
        if (_project is not { } p) return StemMap.Song;
        if (p.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase)) is { } entry) return StemMap.OverlayOfLane(p, entry.Type);
        return StemMap.OverlayOfMidiTrack(p);
    }

    /// <summary>The faint waveform for a lane, null while it is hidden or loading.</summary>
    public Waveform? For(string lane) => Shown ? Get(SourceOf(lane), normalised: true) : null;

    /// <summary>A stem or the song for an audio row ("song", "drums", "kit_snare"), at its true level.</summary>
    public Waveform? Row(string source) => Get(source, normalised: false);

    private Waveform? Get(string source, bool normalised)
    {
        if (_project is not { } p) return null;
        if (!_sources.TryGetValue(source, out var entry))
        {
            _sources[source] = (null, null, null);
            int generation = _generation;
            studio.Background(() =>
            {
                PeaksResult result;
                try { result = StemPeaks.Get(p, source); }
                catch (Exception e) when (e is IOException or ArgumentException or KeyNotFoundException or InvalidOperationException) { App.Trace($"waveform {source}: {e.Message}"); return; }
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _generation) return;
                    Loads.Add((source, result.Cached, result.Milliseconds, result.Bytes));
                    App.Trace($"waveform {source}: {(result.Cached ? "loaded" : "built")} in {result.Milliseconds:0} ms, {result.Bytes / 1024} KB");
                    _sources[source] = (result.Peaks, new Waveform(result.Peaks), new Waveform(result.Peaks, normalise: true));
                    Version++;
                    changed();
                });
            });
            return null;
        }
        return normalised ? entry.Normalised : entry.Plain;
    }
}
