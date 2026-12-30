using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Separation;

namespace HSAssist.Server;

/// <summary>
/// Separated stems shared by every project of the same song: one folder per song, named by the
/// SHA-256 of its file, under out/app/stems. Stems are 24-bit FLAC (see <see cref="FlacWriter"/>),
/// with the transcription and the level factors in stems.json, so a second project of a song skips
/// separation and costs no extra disk. The decoded song and the song without drums that playback
/// streams are kept there the same way.
/// </summary>
public sealed class StemCache(string root)
{
    /// <param name="Whole">Written by <see cref="Save"/> when it was done (0.2.3 and earlier did not say).</param>
    private sealed record Manifest(Dictionary<string, double> Gains, bool Whole = false);

    private readonly object _gate = new();

    public string Root { get; } = root;

    public string Folder(string hash) => Path.Combine(Root, HSAssist.Core.IO.PathRule.NameOf(hash));

    private string ManifestPath(string hash) => Path.Combine(Folder(hash), "stems.json");

    /// <summary>The song's stems are there, all that were made when it was separated, with their levels.</summary>
    public bool Has(string hash) => StemsOf(hash, Load(hash)) is not null;

    /// <summary>
    /// The kit stems saved with the song's drums ("kit_snare"), or null when its stems are not all there. <see cref="Save"/> writes
    /// the levels last and all at once, the drums' first.
    /// </summary>
    private List<string>? StemsOf(string hash, Manifest manifest)
    {
        string File(string name) => Path.Combine(Folder(hash), name);
        var saved = manifest.Gains.Keys.TakeWhile(IsStem).ToList();
        if (saved.FirstOrDefault() != "drums" || !saved.All(name => System.IO.File.Exists(File(name + ".flac")))) return null;
        if (!manifest.Whole)
        {
            // Earlier versions also played the stems of a save that was cut off: each was then written again, and a level noted for it.
            // The files' times tell them apart. A whole save made the stems, then the hits, then the list; after a cut-off one the
            // hits are missing, older than a stem that was played, or were made at a later opening, after the list.
            DateTime Time(string name) => System.IO.File.GetLastWriteTimeUtc(File(name));
            var hits = Time(TranscribedHitsFile.Name);
            if (hits > Time("stems.json") || saved.Any(name => Time(name + ".flac") > hits)) return null;
        }
        return saved[1..];
    }

    private static bool IsStem(string name) => name == "drums" || name.StartsWith("kit_", StringComparison.Ordinal);

    private Manifest Load(string hash)
    {
        try
        {
            return File.Exists(ManifestPath(hash))
                && JsonSerializer.Deserialize<Manifest>(HSAssist.Core.IO.AtomicFile.ReadAllText(ManifestPath(hash))) is { Gains: not null } manifest
                ? manifest
                : new Manifest([]);
        }
        catch (JsonException) { return new Manifest([]); }
    }

    private void SaveGain(string hash, string name, double gain)
    {
        var manifest = Load(hash);
        manifest.Gains[name] = gain;
        HSAssist.Core.IO.AtomicFile.WriteAllText(ManifestPath(hash), JsonSerializer.Serialize(manifest));
    }

    /// <summary>A cached stem's file ("drums", "kit_snare") and the factor that restores its level, or null when it is not cached (for a stem: not with all the others).</summary>
    public (string Path, double Gain)? FileOf(string hash, string name)
    {
        lock (_gate)
        {
            string path = Path.Combine(Folder(hash), name + ".flac");
            var manifest = Load(hash);
            if (IsStem(name) && (StemsOf(hash, manifest) is not { } kit || name != "drums" && !kit.Contains(name))) return null;
            return File.Exists(path) && manifest.Gains.TryGetValue(name, out double gain) ? (path, gain) : null;
        }
    }

    /// <summary>One cached stem ("drums", "kit_snare"), decoded now.</summary>
    public AudioBuffer ReadStem(string hash, string name)
    {
        lock (_gate)
        {
            var gains = Load(hash).Gains;
            return FlacWriter.Read(Path.Combine(Folder(hash), name + ".flac"), gains.GetValueOrDefault(name, 1));
        }
    }

    /// <summary>
    /// The song's stems as names only (no audio decoded: placeholders of one sample), with its saved
    /// transcription and grid; null when either is missing (then <see cref="TryLoad"/> is needed).
    /// </summary>
    /// <param name="needKit">The kit split's model is installed: a song separated without it is not complete (separated again, now with it).</param>
    public PrecomputedStems? TryLoadNames(string hash, bool needKit = true)
    {
        lock (_gate)
        {
            if (StemsOf(hash, Load(hash)) is not { } names) return null;
            string dir = Folder(hash);
            string transcribed = Path.Combine(dir, TranscribedHitsFile.Name);
            var grid = LoadGrid(hash);
            if (!Complete(names.Count, needKit) || !File.Exists(transcribed) || grid is null) return null;
            static AudioBuffer Tiny() => new(44100, [new float[1], new float[1]]);
            var kit = names.ToDictionary(name => name["kit_".Length..], _ => Tiny());
            return new PrecomputedStems(Tiny(), new StemSet(kit), TranscribedHitsFile.Read(transcribed), grid);
        }
    }

    /// <summary>The song's stems and transcription, or null when this song was never separated.</summary>
    /// <inheritdoc cref="TryLoadNames"/>
    public PrecomputedStems? TryLoad(string hash, bool needKit = true)
    {
        lock (_gate)
        {
            var manifest = Load(hash);
            if (StemsOf(hash, manifest) is not { } names || !Complete(names.Count, needKit)) return null;
            string dir = Folder(hash);
            AudioBuffer Read(string name) => FlacWriter.Read(Path.Combine(dir, name + ".flac"), manifest.Gains[name]);
            // The FLAC files decode on all cores at once (7 files: about 7 times faster than one by one).
            var read = names.Append("drums").AsParallel().Select(name => (name, Read(name))).ToDictionary(x => x.name, x => x.Item2);
            var kit = names.ToDictionary(name => name["kit_".Length..], name => read[name]);
            string transcribed = Path.Combine(dir, TranscribedHitsFile.Name);
            return new PrecomputedStems(read["drums"], new StemSet(kit), File.Exists(transcribed) ? TranscribedHitsFile.Read(transcribed) : null, LoadGrid(hash));
        }
    }

    /// <summary>
    /// Whether these are all the stems this computer would make: the kit's, or, with no kit split model installed, the
    /// drum stem alone (asking for kit stems it cannot make separated the song again at every opening).
    /// </summary>
    private static bool Complete(int kitStems, bool needKit) => kitStems >= 4 || (kitStems == 0 && !needKit);

    /// <summary>Deletes a playback file that is no longer right.</summary>
    public void Drop(string hash, string name)
    {
        lock (_gate)
        {
            string path = Path.Combine(Folder(hash), name + ".flac");
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* playing in another window: never used again anyway */ }
        }
    }

    private sealed record GridFile(List<double> BeatTimes, int BeatsPerBar, List<HSAssist.Core.Beats.TempoSegment> Segments, double DurationSeconds);

    private string GridPath(string hash) => Path.Combine(Folder(hash), "grid.json");

    /// <summary>The checked beat grid saved with a song's stems, or null (then the beat tracker runs).</summary>
    public HSAssist.Core.Beats.BeatGrid? LoadGrid(string hash)
    {
        try
        {
            if (!File.Exists(GridPath(hash))) return null;
            var g = JsonSerializer.Deserialize<GridFile>(HSAssist.Core.IO.AtomicFile.ReadAllText(GridPath(hash)));
            return g is null ? null : new HSAssist.Core.Beats.BeatGrid(g.BeatTimes, g.BeatsPerBar, g.Segments, g.DurationSeconds);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or IOException) { return null; }
    }

    public void SaveGrid(string hash, HSAssist.Core.Beats.BeatGrid grid)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Folder(hash));
            HSAssist.Core.IO.AtomicFile.WriteAllText(GridPath(hash), JsonSerializer.Serialize(new GridFile([.. grid.BeatTimes], grid.BeatsPerBar, [.. grid.Segments], grid.DurationSeconds)));
        }
    }

    /// <summary>Stores a song's stems and transcription. They count (<see cref="Has"/>) once the levels are written, which is last.</summary>
    public void Save(string hash, AudioBuffer drums, StemSet kit, IEnumerable<HSAssist.Core.Drums.DrumHit> transcribed)
    {
        lock (_gate)
        {
            string dir = Folder(hash);
            Directory.CreateDirectory(dir);
            // From here on what is there no longer belongs together.
            HSAssist.Core.IO.AtomicFile.WriteAllText(ManifestPath(hash), JsonSerializer.Serialize(new Manifest([])));
            var gains = new Dictionary<string, double> { ["drums"] = FlacWriter.Write(Path.Combine(dir, "drums.flac"), drums) };
            foreach (string stem in kit.Names)
                gains[$"kit_{stem}"] = FlacWriter.Write(Path.Combine(dir, $"kit_{stem}.flac"), kit[stem]);
            TranscribedHitsFile.Write(Path.Combine(dir, TranscribedHitsFile.Name), transcribed);
            HSAssist.Core.IO.AtomicFile.WriteAllText(ManifestPath(hash), JsonSerializer.Serialize(new Manifest(gains, Whole: true)));
        }
    }

    /// <summary>
    /// A file playback streams (song, nodrums, drums, kit_*), made once, and the factor the player
    /// multiplies it by to get the true level.
    /// </summary>
    public (string Path, double Gain) Playback(string hash, string name, Func<AudioBuffer> make)
    {
        lock (_gate)
        {
            string path = Path.Combine(Folder(hash), name + ".flac");
            var gains = Load(hash).Gains;
            if (File.Exists(path) && gains.TryGetValue(name, out double gain)) return (path, gain);
            Directory.CreateDirectory(Folder(hash));
            gain = FlacWriter.Write(path, make());
            SaveGain(hash, name, gain);
            return (path, gain);
        }
    }
}
