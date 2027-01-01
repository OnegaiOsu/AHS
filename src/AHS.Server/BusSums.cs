using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Effects;
using AHS.Core.IO;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server.Playback;

namespace AHS.Server;

/// <summary>
/// Devices of a group or Main that react to how loud everything together is (a compressor, a limiter, saturation). In
/// playback they work on the sum; osu! plays every sound's file by itself. For those, the sounds of one moment are summed at
/// their levels, run through the devices together, and become one file. Devices that treat each sound the same whatever plays
/// with it (EQ, reverb, a gain) stay baked into each sound: that sounds the same and needs fewer files. Which kind a chain is
/// gets measured, once for each of its states. A moment the devices leave as it was (a limiter nothing reached) stays apart too.
/// What still rings from an earlier moment is not held down again: its file plays to its end as it is.
/// </summary>
internal sealed class BusSums
{
    private readonly ProjectSession _p;
    private readonly PluginService? _plugins;
    private readonly SoundNamer _sounds, _own;
    private readonly OsuEndpoints.OsuSettings _settings;
    private readonly bool _render;
    private readonly List<ApplyWarning> _notes;
    private readonly List<TrackGroup> _groups;
    private readonly HashSet<string> _summed = new(StringComparer.OrdinalIgnoreCase), _looked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Under this the difference between two sounds is not heard (-40 dB, as power).</summary>
    private const double Same = 1e-4;
    /// <summary>Sounds this close (ms, from the first one) are one moment, as the export groups them.</summary>
    private const double MomentMs = 15;

    public BusSums(ProjectSession p, PluginService? plugins, SoundNamer sounds, OsuEndpoints.OsuSettings settings, bool render, List<ApplyWarning> notes)
    {
        (_p, _plugins, _sounds, _settings, _render, _notes) = (p, plugins, sounds, settings, render, notes);
        _groups = TrackGroups.Load(p);
        _own = new SoundNamer(p, plugins, notes) { OwnOnly = true, Kept = sounds.Kept };
        foreach (string bus in _groups.Select(g => g.Key).Append(MainTrack.Id))
            if (sounds.Chains.Of(bus).Active.Count > 0 && ReactsToTheSum(bus)) _summed.Add(bus);
    }

    /// <summary>The bus whose devices a lane's sounds meet together: Main when its devices react to the sum, else the lane's group (null: none does).</summary>
    private string? BusOf(string lane) =>
        _summed.Contains(MainTrack.Id) ? MainTrack.Id : TrackGroups.Of(_groups, lane) is { } g && _summed.Contains(g.Key) ? g.Key : null;

    /// <summary>The namer for a lane's sounds with only its own devices (null: the lane meets no such bus, its sounds are whole already).</summary>
    public SoundNamer? OwnSounds(string lane) => BusOf(lane) is null ? null : _own;

    /// <summary>A key of a track that is a group's or Main's.</summary>
    public static bool IsBus(string key) => key == MainTrack.Id || key.StartsWith("group:", StringComparison.Ordinal);

    private string NameOf(string bus) => bus == MainTrack.Id ? "Main" : $"The group \"{_groups.First(g => g.Key == bus).Name}\"";

    /// <summary>How many moments <see cref="Combine"/> goes through (for the progress).</summary>
    public int Steps(List<OsuEndpoints.LanePlaced> all) => all.Where(x => x.OwnFile is not null).GroupBy(x => BusOf(x.Lane)).Sum(bus => Moments(bus).Count());

    /// <summary>The placed sounds with each moment's on such a bus as one, where that is heard.</summary>
    public List<OsuEndpoints.LanePlaced> Combine(List<OsuEndpoints.LanePlaced> all, Action? step = null)
    {
        if (_summed.Count == 0) return all;
        var done = new List<OsuEndpoints.LanePlaced>();
        foreach (var bus in all.GroupBy(x => x.OwnFile is null ? null : BusOf(x.Lane)))
        {
            if (bus.Key is null) { done.AddRange(bus); continue; }
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExportProgress.Current?.Track(bus.Key, TrackNames.Of(_p, bus.Key));
            foreach (var moment in Moments(bus))
            {
                step?.Invoke();
                if (Sum(bus.Key, moment) is { } sum) { done.Add(sum); files.Add(sum.File); }
                else done.AddRange(moment);
            }
            if (files.Count > 0)
                _notes.Add(new("bus-sum", $"{NameOf(bus.Key)}: {string.Join(", ", _sounds.Chains.Of(bus.Key).Active.Select(d => d.Name))} {(_sounds.Chains.Of(bus.Key).Active.Count == 1 ? "works" : "work")} on all sounds of a moment together ({files.Count} file{(files.Count == 1 ? "" : "s")}), but not on what still rings from before.", Note: true));
        }
        return done;
    }

    internal static IEnumerable<List<OsuEndpoints.LanePlaced>> Moments(IEnumerable<OsuEndpoints.LanePlaced> placed)
    {
        List<OsuEndpoints.LanePlaced>? moment = null;
        foreach (var x in placed.OrderBy(x => x.Ms))
        {
            if (moment is not null && x.Ms - moment[0].Ms <= MomentMs) { moment.Add(x); continue; }
            if (moment is not null) yield return moment;
            moment = [x];
        }
        if (moment is not null) yield return moment;
    }

    /// <summary>One sound of a moment: its level as it leaves its lane (dB, in the export's level steps; with what osu! plays its slot at against a hitnormal) and when it starts after the moment's first.</summary>
    private sealed record Part(OsuEndpoints.LanePlaced Sound, string? Group, double Db, double GroupGain, double OffsetMs)
    {
        /// <summary>Its level behind its group's fader.</summary>
        public double Level => Math.Pow(10, Db / 20) * GroupGain;
    }

    /// <summary>A moment's sounds through the bus together, as one placed sound; null when that is the same as each by itself.</summary>
    private OsuEndpoints.LanePlaced? Sum(string bus, List<OsuEndpoints.LanePlaced> moment)
    {
        double step = _settings.LevelStepDb > 0 ? _settings.LevelStepDb : 0.1, time = moment[0].Time, loudest = 0;
        var parts = new List<Part>();
        foreach (var x in moment.OrderBy(x => x.Lane, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.OwnFile, StringComparer.OrdinalIgnoreCase))
        {
            string? group = TrackGroups.Of(_groups, x.Lane)?.Key;
            double amplitude = OsuEndpoints.LaneAmplitude(_p, _sounds.Automation, x.Lane, x.Time, group), slot = x.Slot.Sound.Level() / OsuVolume.Normal;
            double groupGain = group is null ? 1 : OsuEndpoints.Fader(_p, group);
            loudest = Math.Max(loudest, amplitude * slot * groupGain);
            if (amplitude <= 1e-5) continue;
            parts.Add(new(x, group, Math.Round(20 * Math.Log10(amplitude) / step) * step + 20 * Math.Log10(slot), groupGain, Math.Round(x.Ms - moment[0].Ms)));
        }
        if (parts.Count == 0 || loudest <= 1e-5) return null;
        string path = PathOf(bus, parts, time);
        // Whether the sounds' own files do is another question since a pan comes before the bus in them: answers from before do not count for those.
        string apart = (parts.Any(x => _sounds.PansFirstAt(x.Sound.Lane, x.Sound.Time)) ? RenderCache.Ask(path[..^".wav".Length] + "-pan.wav") : path) + ".apart";
        if (File.Exists(apart)) return null;
        bool there = PackedSound.Exists(path);
        if (there) BrokenMark.Tell(path, _notes);
        if (!there && RenderAhead.Looking && _looked.Add(path)) RenderAhead.Want(bus);
        if (!there && _render)
        {
            using var making = ExportProgress.Current?.Making(bus);
            int said = _notes.Count;
            var (together, separate) = Render(parts, time);
            if (Difference(together, separate) < Same)
            {
                Directory.CreateDirectory(_sounds.Folder);
                AtomicFile.WriteAllText(apart, "");
                return null;
            }
            Directory.CreateDirectory(_sounds.Folder);
            SampleBouncer.Save(path, together);
            BrokenMark.Set(path, _notes.Skip(said));
        }
        // One sound now: it plays where the moment's hitnormal did, or else its loudest sound, at the volume that one had.
        var lead = parts.OrderBy(x => x.Sound.Slot.Sound == OsuHitsound.Normal ? 0 : 1).ThenByDescending(x => Math.Round(x.Level, 6)).ThenBy(x => x.Sound.Priority).First().Sound;
        return lead with
        {
            Lane = bus, Name = bus == MainTrack.Id ? "Main" : _groups.First(g => g.Key == bus).Name, File = path, OwnFile = null,
            Time = time, Ms = moment[0].Ms, Volume = OsuEndpoints.GreenLine(loudest * OsuVolume.Normal / lead.Slot.Sound.Level() * OsuEndpoints.Fader(_p, MainTrack.Id)),
            Of = [.. parts.Select(x => (x.Sound.Lane, x.OffsetMs / 1000))],
        };
    }

    /// <summary>The cache file of a moment: named by its sounds, their levels and places, and the devices they meet as they are set there.</summary>
    private string PathOf(string bus, List<Part> parts, double time)
    {
        var text = new StringBuilder($"sum2|{_sounds.Rules}|{_settings.TrimLatePeaks}");
        foreach (var x in parts)
        {
            text.Append(CultureInfo.InvariantCulture, $"|{SampleBouncer.ContentOf(x.Sound.OwnFile!, _sounds.Folder)}|{x.Group}|{x.Db:0.##}|{x.GroupGain:0.####}|{x.OffsetMs}");
        }
        // Main also hears what rings on in the groups.
        double Longest(bool main) => parts.Max(x => x.OffsetMs / 1000 + _own.Length(x.Sound.OwnFile!) + (main && x.Group is { } g ? _own.Rings(g) : 0));
        foreach (string owner in parts.Select(x => x.Group).OfType<string>().Distinct().Append(MainTrack.Id)) text.Append('|').Append(_own.ChainKeyAt(owner, time, _own.Automates(owner) ? Longest(owner == MainTrack.Id) : 0).Key);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16].ToLowerInvariant();
        string label = string.Concat((bus == MainTrack.Id ? "main" : _groups.First(g => g.Key == bus).Name).Where(char.IsLetterOrDigit).Take(16));
        return RenderCache.Ask(Path.Combine(_sounds.Folder, $"sum-{label}-{hash}.wav"));
    }

    /// <summary>
    /// The moment as playback's buses make it (each group's sounds summed through its devices, those and the others through
    /// Main's), and as osu! would add up the sounds' own files; both without the level the green line carries.
    /// </summary>
    private (AudioBuffer Together, AudioBuffer Separate) Render(List<Part> parts, double time)
    {
        double loudest = parts.Max(x => x.Level);
        var buses = parts.GroupBy(x => x.Group).Select(g => (Audio: Through(g.Key, Mix([.. g.Select(x => (Read(x.Sound.OwnFile!), Math.Pow(10, x.Db / 20), x.OffsetMs))]), time), g.First().GroupGain, 0.0)).ToList();
        var together = Mix([(Through(MainTrack.Id, Mix(buses), time), 1 / loudest, 0)]);
        return (together, Mix([.. parts.Select(x => (Read(x.Sound.File), x.Level / loudest, x.OffsetMs))]));
    }

    private AudioBuffer Through(string? owner, AudioBuffer audio, double time)
    {
        if (owner is null) return audio;
        var chain = _sounds.Chains.Of(owner);
        var (bpm, _, beatsPerBar) = ChainEndpoints.MusicalAt(_p, time);
        return chain.Active.Count == 0 ? audio : Renderer(owner, chain, _own.ChainKeyAt(owner, time, audio.Length / (double)audio.SampleRate).Automation, bpm, beatsPerBar)(audio);
    }

    private Func<AudioBuffer, AudioBuffer> Renderer(string owner, LaneChain chain, IReadOnlyList<DeviceMotion> values, double bpm, int beatsPerBar = 4) =>
        ChainEndpoints.Renderer(_plugins, NameOf(owner), chain, _sounds.Rules, Path.Combine(_sounds.Folder, "tmp"), _notes, values, bpm, beatsPerBar);

    private readonly Dictionary<string, AudioBuffer> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A sound's file as the export would write it: one that peaks late starts at its peak.</summary>
    private AudioBuffer Read(string file)
    {
        if (_read.TryGetValue(file, out var known)) return known;
        var audio = AudioFile.Read(file);
        if (_settings.TrimLatePeaks && SampleChecks.LateCut(audio) > 0) audio = SampleChecks.TrimToPeak(audio);
        if (_read.Count >= 256) _read.Clear();
        return _read[file] = audio.ToStereo();
    }

    internal static AudioBuffer Mix(IReadOnlyList<(AudioBuffer Audio, double Gain, double OffsetMs)> parts)
    {
        int rate = parts.Max(x => x.Audio.SampleRate);
        var placed = parts.Select(x => (Audio: Resampler.Resample(x.Audio.ToStereo(), rate), Gain: (float)x.Gain, At: (int)Math.Round(x.OffsetMs / 1000 * rate))).ToList();
        int length = placed.Max(x => x.At + x.Audio.Length);
        float[][] sum = [new float[length], new float[length]];
        foreach (var (audio, gain, at) in placed)
            for (int c = 0; c < 2; c++)
            {
                float[] from = audio.Channels[c], to = sum[c];
                for (int i = 0; i < from.Length; i++) to[at + i] += from[i] * gain;
            }
        return new AudioBuffer(rate, sum);
    }

    /// <summary>The power of the difference between two sounds, against the first one's.</summary>
    internal static double Difference(AudioBuffer a, AudioBuffer b)
    {
        int rate = Math.Max(a.SampleRate, b.SampleRate);
        a = Resampler.Resample(a.ToStereo(), rate);
        b = Resampler.Resample(b.ToStereo(), rate);
        double difference = 0, level = 0;
        for (int c = 0; c < 2; c++)
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                double x = i < a.Length ? a.Channels[c][i] : 0, y = i < b.Length ? b.Channels[c][i] : 0;
                difference += (x - y) * (x - y);
                level += x * x;
            }
        return difference / Math.Max(level, 1e-12);
    }

    // --- Does a bus's chain react to the sum? Measured, and kept beside the rendered sounds.

    private bool ReactsToTheSum(string bus)
    {
        var chain = _sounds.Chains.Of(bus);
        // Automated devices: as they are set at a few places of the song.
        double length = _p.Mix.DurationSeconds;
        var settings = Enumerable.Range(0, 5).Select(i => _own.ChainKeyAt(bus, length * i / 4, 0).Automation).DistinctBy(ValuesOf).ToList();
        return settings.Any(x => ReactsToTheSum(bus, chain, x));
    }

    private static string ValuesOf(List<DeviceMotion> values) => string.Join(';', values.Select(m => FormattableString.Invariant($"{m.Key}={m.Start}")));

    private bool ReactsToTheSum(string bus, LaneChain chain, List<DeviceMotion> values)
    {
        bool native = chain.Active.All(LaneChain.IsNative);
        string key = ChainFile.StateDigest($"{chain.Key(_sounds.Rules)}|{ValuesOf(values)}");
        string answer = Path.Combine(_sounds.Folder, $"bus-{key[..16].ToLowerInvariant()}.txt");
        if (File.Exists(answer)) return AtomicFile.ReadAllText(answer).Trim() == "sum";
        // Not known yet: the dry run finds out. What it has to do is counted as if it did, so that the count only goes down.
        if (!native && (!_render || _plugins is null)) return RenderAhead.Looking;
        bool sum = ReactsToTheSum(Renderer(bus, chain, values, 120), _sounds.Rules.Rate, chain.Active.Any(d => BuiltInEffect.Of(d.Path) is not null));
        Directory.CreateDirectory(_sounds.Folder);
        AtomicFile.WriteAllText(answer, sum ? "sum" : "each");
        return sum;
    }

    /// <summary>
    /// Two different sounds through the chain one by one and together: a chain that only filters, delays or scales gives the sum
    /// of the two, and a quiet sound quietly. One that sounds a little different every time is held to its own difference.
    /// </summary>
    /// <param name="shapes">Also a hit in a sound that goes on evenly: a transient shaper goes by how the level moves, which two hits at once do alike.</param>
    internal static bool ReactsToTheSum(Func<AudioBuffer, AudioBuffer> chain, int rate, bool shapes = false)
    {
        const double quiet = 0.02;
        AudioBuffer a = Burst(rate, 1), b = Burst(rate, 2);
        AudioBuffer aloneA = chain(a), aloneB = chain(b), together = chain(Mix([(a, 1, 0), (b, 1, 0)])), low = chain(Mix([(a, quiet, 0)])), again = chain(a);
        double own = Math.Max(Same, 4 * Difference(aloneA, again));
        if (Difference(together, Mix([(aloneA, 1, 0), (aloneB, 1, 0)])) > own || Difference(Mix([(aloneA, quiet, 0)]), low) > Math.Max(10 * Same, own)) return true;
        if (!shapes) return false;
        var even = Burst(rate, 2, falls: false);
        return Difference(chain(Mix([(even, 1, 0), (a, 1, 12)])), Mix([(chain(even), 1, 0), (aloneA, 1, 12)])) > own;
    }

    /// <summary>A drum-like test sound, loud (0.9): a falling tone under a burst of noise.</summary>
    private static AudioBuffer Burst(int rate, int seed, bool falls = true)
    {
        var random = new Random(seed);
        int n = rate * 3 / 10;
        var left = new float[n]; var right = new float[n];
        double peak = 0;
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)rate, gone = falls ? t : 0, tone = Math.Sin(2 * Math.PI * (seed == 1 ? 90 : 700) * t) * Math.Exp(-gone * 9), fall = Math.Exp(-gone * (seed == 1 ? 40 : 18));
            left[i] = (float)(tone + 0.6 * fall * (random.NextDouble() * 2 - 1));
            right[i] = (float)(tone + 0.6 * fall * (random.NextDouble() * 2 - 1));
            peak = Math.Max(peak, Math.Max(Math.Abs(left[i]), Math.Abs(right[i])));
        }
        float gain = (float)(0.9 / peak);
        for (int i = 0; i < n; i++) { left[i] *= gain; right[i] *= gain; }
        return new AudioBuffer(rate, [left, right]);
    }
}
