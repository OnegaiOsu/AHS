using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Drums;
using AHS.Core.Refinement;
using AHS.Osu;
using AHS.Plugins;

namespace AHS.Server.Playback;

/// <summary>
/// Turns the project into the arrangement the plug-in host plays. What a hit sounds like follows the osu! export,
/// which is the reference: its sample cut to its box (short fades at a cut start and a cut end), pitched, through the lane's devices,
/// then its pan and its volume (the automation in a straight line, as osu! plays its volume lines; a drum hit has no velocity). The
/// lane's group and Main follow on the sum, as in a DAW (the export runs their devices on each sound by itself), and the level osu!
/// plays the lane's slot at (<see cref="OsuVolume"/>). The devices' automated parameters go along as curves: they move all the
/// time, not only where a hit starts.
/// </summary>
internal sealed class ArrangementBuilder(ProjectSession p, MixState mix, int rate, ChainFile chains, AutomationFile automation)
{
    /// <summary>
    /// Only this MIDI track, as its frozen audio holds it: its instrument, devices and automation. Its fader, group and
    /// Main (all but Main's pitch, which moves the notes themselves) stay live on the frozen audio.
    /// </summary>
    public string? Solo { get; init; }
    /// <summary>A curve is being dragged: pitched samples are played faster or slower at once, not rendered first.</summary>
    public bool Dragging { get; init; }
    /// <summary>Stops the build between two files (decoding a song and its stems for the first time takes seconds).</summary>
    public CancellationToken Cancel { get; init; }
    /// <summary>What the chains have of the settings plug-ins handed over (<see cref="LiveArrangement.Settings"/>).</summary>
    public long Settings { get; init; }

    /// <summary>A note a drum lane's pitched hits play that is not rendered yet: its file, and the time of a hit it is for.</summary>
    public sealed record MissingNote(string Lane, double? Time, string File);
    /// <summary>The notes missing (the instrument's own pitch plays until they are there).</summary>
    public List<MissingNote> MissingNotes { get; } = [];
    /// <summary>What plays where no hitnormal is heard: the project's own one, or else the one of the player's skin at a time. With either, what sounds is noted for <see cref="Fill"/>.</summary>
    private DefaultHitnormal? _own;
    private Func<double, string?>? _skin;
    private bool Fills => _own is not null || _skin is not null;
    private readonly List<(double Time, int Lane, float Level)> _sounds = [];
    /// <summary>Moments that have a hitnormal nobody can switch off here.</summary>
    private readonly List<double> _taken = [];

    /// <summary>What the song slot plays (the checks).</summary>
    public string? SongFile { get; private set; }

    /// <summary>A sample longer than this is pitched while it plays: rendering minutes of audio for one hit is not worth the wait.</summary>
    private const double LongestPitched = 12;
    /// <summary>So many different pitches of one sample are rendered; more (a fine pitch curve) are pitched while they play.</summary>
    private const int MostPitches = 64;

    private readonly List<TrackGroup> _groups = [];
    private readonly LaneChain _main = chains.Of(MainTrack.Id);
    private readonly Dictionary<string, bool> _exists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, double Gain), string> _decoded = [];
    private readonly Dictionary<string, HashSet<double>> _pitches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _long = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string File, SampleTrim? Box, double Pitch), string> _pitched = [];

    /// <summary>A lane's chain and group, looked up once for its thousands of hits.</summary>
    private sealed record Lane(int Index, LaneChain Chain, bool Instrument, bool OwnChain, string? Bus, SampleTrim? Box);

    public LiveArrangement Build()
    {
        Cancel.ThrowIfCancellationRequested();
        if (Solo is null) _groups.AddRange(TrackGroups.Load(p));
        var settings = OsuEndpoints.SettingsOf(p);
        var clips = ClipEndpoints.Load(p);
        var lanes = new List<LiveLane>();
        var hits = new List<LiveHit>();
        var stems = new List<LiveTrack>();
        string? song = null;
        if (Solo is null && mix.Mode != "original")
        {
            _own = OsuEndpoints.HitnormalOf(p, settings) is { } own && Exists(own.Path) ? own : null;
            if (_own is null) _skin = SkinHitnormals.Of(p, settings);
        }
        if (Solo is null)
        {
            song = mix.Mode == "pattern" ? null : LiveAudioCache.Song(p, mix.Mode == "replaced" ? "nodrums" : "song", rate);
            foreach (string name in mix.Stems.Keys)
                if (p.PlaybackAudio(name) is { } audio) stems.Add(new LiveTrack(name, Decoded(audio.Path, audio.Gain)));
            Drums(lanes, hits, clips, settings);
        }
        SongFile = song;
        Midi(lanes, hits, stems, settings);
        // A group with nothing playing in it too, when it has devices: their windows are to show the plug-ins that will be heard.
        var buses = _groups.Select(g => new LiveGroup(g.Key, [.. chains.Of(g.Key).Devices.Where(LaneChain.Installed).Select(Live)], Curves(g.Key, chains.Of(g.Key))))
            .Where(b => b.Devices.Count > 0 || lanes.Any(l => l.Group == b.Id)).ToList();
        return new LiveArrangement(song, stems, lanes, hits, [.. p.Grid.BeatTimes], p.Grid.BeatsPerBar, p.Mix.DurationSeconds, buses,
                                   new LiveGroup(MainTrack.Id, Solo is null ? [.. _main.Devices.Where(LaneChain.Installed).Select(Live)] : [], Solo is null ? Curves(MainTrack.Id, _main) : null), Settings: Settings, Fill: Fill(lanes, settings),
                                   Level: Solo is null ? (float)OsuVolume.Normal : 1);
    }

    /// <summary>The moments (as the export groups them) and what sounds there, for the hitnormal under those without one.</summary>
    private LiveFill? Fill(List<LiveLane> lanes, OsuEndpoints.OsuSettings settings)
    {
        if (!Fills || _sounds.Count == 0) return null;
        const double together = 0.015;
        var moments = new List<(double Time, Dictionary<int, float> Lanes)>();
        foreach (var (time, lane, level) in _sounds.OrderBy(s => s.Time))
        {
            if (moments.Count == 0 || time - moments[^1].Time > together + 1e-9) moments.Add((time, []));
            var there = moments[^1].Lanes;
            there[lane] = Math.Max(level, there.GetValueOrDefault(lane));
        }
        _taken.Sort();
        int taken = 0;
        moments.RemoveAll(m =>
        {
            while (taken < _taken.Count && _taken[taken] < m.Time - 1e-9) taken++;
            return taken < _taken.Count && _taken[taken] - m.Time <= together + 1e-9;
        });
        var sounds = new List<LiveFillSound>();
        var known = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int SoundAt(double time)
        {
            if ((_own is not null ? _own.Path : _skin!(time)) is not { } file) return -1;
            if (known.TryGetValue(file, out int at)) return at;
            try
            {
                string sample = Decoded(file, 1);
                // The export writes the project's one like its other files; the skin's plays as it is.
                int cut = _own is not null && settings.TrimLatePeaks ? LiveAudioCache.LateCut(sample, 0, 0) : 0;
                sounds.Add(new(sample, cut, cut > 0 ? Math.Max(1, rate / 2000) : 0));
                return known[file] = sounds.Count - 1;
            }
            // A skin's silent one can be a file without anything in it.
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException
                                       or System.Runtime.InteropServices.COMException) { return known[file] = -1; }
        }
        var filled = moments.Select(m => (m.Time, m.Lanes, Sound: SoundAt(m.Time))).Where(m => m.Sound >= 0).ToList();
        if (filled.Count == 0) return null;
        int[] Those(Func<LiveLane, bool> which) => [.. lanes.Select((l, at) => (l, at)).Where(x => which(x.l)).Select(x => x.at)];
        float Level(double level) => (float)(level * OsuVolume.Normal);
        return new([.. sounds], _own is null, Level(_own?.At(underSynths: false) ?? 1), _own is { UnderSynths: true } own ? Level(own.At(underSynths: true)) : 0,
            Those(l => OsuEndpoints.SlotFor(p, settings, l.Id).Sound == OsuHitsound.Normal), Those(l => TrackOrder.IsMidi(l.Id)),
            [.. filled.Select(m => m.Time)], [.. filled.Select(m => m.Sound)], [.. filled.Select(m => m.Lanes.Keys.ToArray())], [.. filled.Select(m => m.Lanes.Values.ToArray())]);
    }

    /// <summary>What osu! plays a lane's slot at against a hitnormal. A frozen track's audio is without it: it comes when that plays.</summary>
    private float SlotLevel(OsuEndpoints.OsuSettings settings, string lane) => Solo is null ? (float)OsuEndpoints.SlotLevel(p, settings, lane) : 1;

    internal static LiveDevice Live(ChainDevice d) => new(d.Id, d.File, d.ClassId, d.State, d.Bypass);

    private Lane Describe(string id, int index, SampleTrim? box = null)
    {
        var chain = chains.Of(id);
        bool instrument = chain.Instrument is { Bypass: false } i && LaneChain.Installed(i);
        return new Lane(index, chain, instrument, chain.Active.Count > 0 || instrument, TrackGroups.Of(_groups, id)?.Key, box);
    }

    /// <summary>The automated parameters of the devices that run on a lane, group or Main (a hand on a control overrides its curve). Null: none.</summary>
    private List<LiveCurve>? Curves(string owner, LaneChain chain)
    {
        if (!automation.Devices.TryGetValue(owner, out var own)) return null;
        var running = chain.Active.Select(d => d.Id).ToHashSet();
        if (chain.Instrument is { Bypass: false } i && LaneChain.Installed(i)) running.Add(i.Id);
        List<LiveCurve> curves = [];
        foreach (var (key, curve) in own.OrderBy(c => c.Key, StringComparer.Ordinal))
            if (key.Split(':') is [var device, var parameter] && uint.TryParse(parameter, out uint id) && running.Contains(device)
                && curve.Points.Count > 0 && !automation.Overridden.Contains(AutomationFile.DeviceKeyOf(owner, key)))
                curves.Add(new(device, id, [.. curve.Points.Select(x => x.Time)], [.. curve.Points.Select(x => x.Value)],
                               [.. curve.Points.Select((x, at) => (x.Hold, at)).Where(x => x.Hold).Select(x => x.at)], curve.Step));
        return curves.Count > 0 ? curves : null;
    }

    /// <summary>A hit's level: the lane's, Main's and its group's volume automation (as the export's green lines carry it).</summary>
    internal static float Amplitude(double laneVolume, double mainVolume, double groupVolume = 100) => (float)Math.Clamp(laneVolume / 100 * mainVolume / 100 * (groupVolume / 100), 0, 1);

    /// <summary>The volume automation of a lane's group at a hit (100: no curve, or no group). As Main's, it turns down what goes into the group.</summary>
    private double GroupVolume(Lane lane, double time) => lane.Bus is { } bus ? automation.At(bus, time).Volume : 100;

    private void Drums(List<LiveLane> lanes, List<LiveHit> hits, Dictionary<string, SampleTrim> clips, OsuEndpoints.OsuSettings settings)
    {
        var known = new Dictionary<string, Lane>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in p.Instruments)
        {
            var lane = Describe(id, lanes.Count, clips.GetValueOrDefault(id));
            known.TryAdd(id, lane);
            lanes.Add(new LiveLane(id, [.. lane.Chain.Devices.Where(LaneChain.Installed).Select(Live)],
                                   lane.Chain.Instrument is { } i && LaneChain.Installed(i) ? Live(i) : null, lane.Chain.Note, lane.Chain.LengthSeconds, lane.Bus,
                                   Curves: Curves(id, lane.Chain), Level: SlotLevel(settings, id)));
        }
        if (mix.Mode == "original") return;
        var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
        List<DrumHit> all;
        try { all = [.. p.Hits]; }
        catch (InvalidOperationException) { all = [.. p.Hits]; }      // changed while copying: once more
        foreach (var hit in all)
        {
            Cancel.ThrowIfCancellationRequested();
            if (hit.Silent) continue;
            string id = hit.Instrument ?? LaneTypes.SampleLaneOf(hit.Lane);
            if (!known.TryGetValue(id, out var lane)) continue;
            double time = hit.OutputTime;
            AutomationValues own = automation.At(id, time), main = automation.At(MainTrack.Id, time);
            var values = MainTrack.Combine(own, main);
            float volume = Amplitude(own.Volume, main.Volume, GroupVolume(lane, time));
            // With devices on the lane, the pan and the volume come after them, as osu! plays the finished file (a limiter must
            // not undo the volume, a stereo reverb is panned whole). Without, each hit carries its own: one ringing keeps it.
            var (left, right) = AHS.Core.Audio.PanLaw.Gains(values.Pan);
            float gain = lane.OwnChain ? 1 : volume, post = lane.OwnChain ? volume : 1;
            var (voiceL, voiceR) = lane.OwnChain ? (gain, gain) : (gain * left, gain * right);
            var (panL, panR) = lane.OwnChain ? (left, right) : (1f, 1f);
            void Add(string? sample, int start, int end, double step, float level, int fadeIn, int fadeOut)
            {
                hits.Add(new(time, lane.Index, sample, start, end, voiceL * level, voiceR * level, step, (float)(lane.Instrument ? lane.Chain.Velocity : 1),
                             PostGain: post, PanL: panL, PanR: panR, FadeIn: fadeIn, FadeOut: fadeOut));
                if (Fills) _sounds.Add((time, lane.Index, volume));
            }

            IReadOnlyList<string> files;
            var box = lane.Box;
            if (lane.Instrument)
            {
                // The instrument itself plays the lane's note; a pitched hit is that note rendered and played faster or slower, as exported.
                string? note = Math.Abs(values.Pitch) < 1e-9 ? null : RenderedNote(id, time);
                if (note is null) { Add(null, 0, 0, 1, 1, 0, 0); continue; }
                files = [note];
                box = null;
            }
            else if (mix.Trial?.Lane == id) { files = [mix.Trial.Path]; box = null; }
            else files = MixRenderer.SamplesFor(hit, id, FilesOf);
            foreach (string file in files)
            {
                if (!Exists(file)) continue;
                try
                {
                    var (sample, start, end, step, fadeIn, fadeOut) = Sample(file, box, values.Pitch);
                    // A sound that peaks late is cut to its peak by the export (its setting): here the hit starts there too.
                    int cut = settings.TrimLatePeaks ? LiveAudioCache.LateCut(sample, start, end, step) : 0;
                    Add(sample, start + cut, end, step, box is null ? 1 : (float)Math.Pow(10, box.GainDb / 20), cut > 0 ? Math.Max(1, (int)(rate / 2000 * step)) : fadeIn, fadeOut);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException
                                           or System.Runtime.InteropServices.COMException) { /* an unreadable sample: the others play */ }
            }
        }
    }

    /// <summary>A sample as it plays: its file, the part of it (frames), its speed, and the fades at a cut start and a cut end.</summary>
    private (string File, int Start, int End, double Step, int FadeIn, int FadeOut) Sample(string file, SampleTrim? box, double pitch)
    {
        bool cut = box is { EndMs: > 0 };
        if (Math.Abs(pitch) > 1e-9 && !Dragging && Worth(file, pitch))
            return (Pitched(file, box, pitch), 0, 0, 1, 0, 0);
        string decoded = Decoded(file, 1);
        int start = box is null ? 0 : (int)Math.Round(Math.Max(0, box.StartMs) / 1000 * rate);
        int end = cut ? Math.Max(start + 1, (int)Math.Round(box!.EndMs / 1000 * rate)) : 0;
        return (decoded, start, end, Math.Pow(2, pitch / 12), LiveAudioCache.FadeIn(decoded, start, end), cut ? Math.Min(end - start, rate / 500) : 0);
    }

    private bool Worth(string file, double pitch)
    {
        if (!_pitches.TryGetValue(file, out var set)) _pitches[file] = set = [];
        if (set.Contains(pitch)) return true;
        if (set.Count >= MostPitches) return false;
        // Its decoded file is stereo float: 8 bytes a frame.
        if (!_long.TryGetValue(file, out bool tooLong)) _long[file] = tooLong = new FileInfo(Decoded(file, 1)).Length > LongestPitched * rate * 8;
        if (tooLong) return false;
        set.Add(pitch);
        return true;
    }

    private string Pitched(string file, SampleTrim? box, double pitch)
    {
        Cancel.ThrowIfCancellationRequested();
        return _pitched.TryGetValue((file, box, pitch), out var known) ? known : _pitched[(file, box, pitch)] = LiveAudioCache.Pitched(file, box, pitch, rate);
    }

    private readonly Dictionary<(string Lane, double Tempo), string?> _notes = [];

    /// <summary>A drum lane's instrument note as the export renders it (null: not rendered yet), one for each tempo of the song, or one a hit when its parameters are automated.</summary>
    private string? RenderedNote(string lane, double time)
    {
        bool automated = ChainEndpoints.NoteAutomated(automation, chains, lane);
        var key = (lane, automated ? 0 : ChainEndpoints.NoteTempo(p.Grid, time));
        if (!automated && _notes.TryGetValue(key, out var known)) return known;
        string? file = ChainEndpoints.NoteFile(p, null, lane, render: false, time: time, automation: automated ? automation : null);
        if (file is not null && !PackedSound.Exists(file))
        {
            if (MissingNotes.Count < 200) MissingNotes.Add(new(lane, time, file));
            file = null;
        }
        if (!automated) _notes[key] = file;
        return file;
    }

    /// <summary>MIDI tracks: lanes whose instrument plays each note at its own pitch, length and velocity.</summary>
    private void Midi(List<LiveLane> lanes, List<LiveHit> hits, List<LiveTrack> stems, OsuEndpoints.OsuSettings settings)
    {
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            if (Solo is not null && track.Id != Solo) continue;
            if (track.Frozen && Solo is null)
            {
                string frozen = MidiTracks.FrozenPath(p, track.Id), old = MidiTracks.OldFrozenPath(p, track.Id);
                if (File.Exists(frozen)) { Frozen(track, frozen, lanes, hits, settings); continue; }
                // Frozen before its fader, group and Main stayed live: that audio has Main in it, so it joins after Main.
                if (File.Exists(old))
                {
                    stems.Add(new LiveTrack($"frozen:{track.Id}", Decoded(old, 1)));
                    if (Fills && !track.Muted && OsuEndpoints.SlotFor(p, settings, track.Lane).Sound == OsuHitsound.Normal) _taken.AddRange(MidiTracks.Played(track).Select(n => n.Time));
                    continue;
                }
                // Its audio is gone: the instrument plays.
            }
            var lane = Describe(track.Lane, lanes.Count);
            var instrument = lane.Chain.Instrument is { } i && LaneChain.Installed(i) ? Live(i) : null;
            List<LiveDevice> devices = [.. lane.Chain.Devices.Where(LaneChain.Installed).Select(Live)];
            // Without an instrument nothing plays there, but its devices are playback's all the same, as a lane's without a hit.
            if (instrument is null && (devices.Count == 0 || Solo is not null)) continue;
            lanes.Add(new LiveLane(track.Lane, devices, instrument, Group: lane.Bus, Curves: Curves(track.Lane, lane.Chain), Level: SlotLevel(settings, track.Lane)));
            if (instrument is null || track.Muted) continue;
            foreach (var n in MidiTracks.Played(track))
            {
                // The track's automation as a lane's: volume and pan after its devices, and pitch in whole semitones; Main's on top.
                AutomationValues own = automation.At(track.Lane, n.Time), main = automation.At(MainTrack.Id, n.Time);
                var values = MainTrack.Combine(own, main);
                var (left, right) = AHS.Core.Audio.PanLaw.Gains(Solo is null ? values.Pan : own.Pan);
                int pitch = Math.Clamp(n.Pitch + (int)Math.Round(values.Pitch), 0, 127);
                hits.Add(new(n.Time, lane.Index, null, 0, 0, 1, 1, 1, (float)n.Velocity, pitch, n.Length,
                             PostGain: Amplitude(own.Volume, Solo is null ? main.Volume : 100, GroupVolume(lane, n.Time)), PanL: left, PanR: right));
                if (Fills) _sounds.Add((n.Time, lane.Index, Amplitude(own.Volume, main.Volume, GroupVolume(lane, n.Time))));
            }
        }
    }

    /// <summary>
    /// A frozen track: its audio on its lane, so its fader, its group's devices and Main work on it as on the instrument.
    /// Main's volume and pan automation and its group's volume still follow its notes, and the devices' curves are told of them.
    /// </summary>
    private void Frozen(MidiTrack track, string file, List<LiveLane> lanes, List<LiveHit> hits, OsuEndpoints.OsuSettings settings)
    {
        var lane = Describe(track.Lane, lanes.Count);
        lanes.Add(new LiveLane(track.Lane, [], Group: lane.Bus, Audio: track.Muted ? null : Decoded(file, 1), Level: SlotLevel(settings, track.Lane)));
        bool moves = automation.Lanes.ContainsKey(MainTrack.Id) || automation.Pans.ContainsKey(MainTrack.Id)
                     || automation.Devices.ContainsKey(MainTrack.Id) || lane.Bus is { } bus && (automation.Devices.ContainsKey(bus) || automation.Has(bus, AutomationParameter.Volume));
        if (track.Muted || !moves && !Fills) return;
        foreach (var n in MidiTracks.Played(track))
        {
            AutomationValues own = automation.At(track.Lane, n.Time), main = automation.At(MainTrack.Id, n.Time);
            if (Fills) _sounds.Add((n.Time, lane.Index, Amplitude(own.Volume, main.Volume, GroupVolume(lane, n.Time))));
            if (!moves) continue;
            var (left, right) = AHS.Core.Audio.PanLaw.Gains(main.Pan);
            hits.Add(new(n.Time, lane.Index, null, 0, 0, 1, 1, 1, 0, NoteSeconds: n.Length, PostGain: Amplitude(100, main.Volume, GroupVolume(lane, n.Time)), PanL: left, PanR: right));
        }
    }

    private bool Exists(string file) => _exists.TryGetValue(file, out bool known) ? known : _exists[file] = File.Exists(file);

    private string Decoded(string path, double gain)
    {
        Cancel.ThrowIfCancellationRequested();
        return _decoded.TryGetValue((path, gain), out var known) ? known : _decoded[(path, gain)] = LiveAudioCache.Decoded(path, gain, rate);
    }
}
