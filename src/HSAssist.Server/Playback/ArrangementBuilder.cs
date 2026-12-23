using HSAssist.Core.Automation;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Osu;
using HSAssist.Plugins;
using Mapping_Tools.Core.Audio;

namespace HSAssist.Server.Playback;

/// <summary>
/// Turns the project into the arrangement the plug-in host plays. What a hit sounds like follows the osu! export,
/// which is the reference: its sample cut to its box (2 ms fade at a cut end), pitched, through the lane's devices,
/// then its pan and its volume (the automation and the export's velocity steps on osu!'s volume curve). The lane's
/// group and Main follow on the sum, as in a DAW (the export runs their devices on each sound by itself).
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

    /// <summary>A note a drum lane's pitched hits play that is not rendered yet: its file, and the hit's time when automation makes it that hit's own.</summary>
    public sealed record MissingNote(string Lane, double? Time, string File);
    /// <summary>The notes missing (the instrument's own pitch plays until they are there).</summary>
    public List<MissingNote> MissingNotes { get; } = [];
    /// <summary>What the song slot plays (the checks).</summary>
    public string? SongFile { get; private set; }

    /// <summary>A sample longer than this is pitched while it plays: rendering minutes of audio for one hit is not worth the wait.</summary>
    private const double LongestPitched = 12;
    /// <summary>So many different pitches of one sample are rendered; more (a fine pitch curve) are pitched while they play.</summary>
    private const int MostPitches = 64;

    private readonly List<TrackGroup> _groups = [];
    private readonly LaneChain _main = chains.Of(MainTrack.Id);
    private HashSet<string> _mainActive = [];
    private readonly Dictionary<string, bool> _exists = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, double Gain), string> _decoded = [];
    private readonly Dictionary<string, HashSet<double>> _pitches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A lane's chain and what it automates, looked up once for its thousands of hits.</summary>
    private sealed record Lane(int Index, LaneChain Chain, bool Instrument, bool OwnChain, HashSet<string> Active, string? Bus, HashSet<string> BusActive, SampleTrim? Box, bool Automated);

    public LiveArrangement Build()
    {
        if (Solo is null) _groups.AddRange(TrackGroups.Load(p));
        if (Solo is null) _mainActive = [.. _main.Active.Select(d => d.Id)];
        var settings = OsuEndpoints.SettingsOf(p);
        var clips = ClipEndpoints.Load(p);
        var lanes = new List<LiveLane>();
        var hits = new List<LiveHit>();
        var stems = new List<LiveTrack>();
        string? song = null;
        if (Solo is null)
        {
            song = mix.Mode == "pattern" ? null : LiveAudioCache.Song(p, mix.Mode == "replaced" ? "nodrums" : "song", rate);
            foreach (string name in mix.Stems.Keys)
                if (p.PlaybackAudio(name) is { } audio) stems.Add(new LiveTrack(name, Decoded(audio.Path, audio.Gain)));
            Drums(lanes, hits, clips, settings);
        }
        SongFile = song;
        Midi(lanes, hits, stems);
        var buses = _groups.Where(g => lanes.Any(l => l.Group == g.Key))
            .Select(g => new LiveGroup(g.Key, [.. chains.Of(g.Key).Devices.Where(LaneChain.Installed).Select(Live)])).ToList();
        return new LiveArrangement(song, stems, lanes, hits, [.. p.Grid.BeatTimes], p.Grid.BeatsPerBar, p.Mix.DurationSeconds, buses,
                                   new LiveGroup(MainTrack.Id, Solo is null ? [.. _main.Devices.Where(LaneChain.Installed).Select(Live)] : []));
    }

    private static LiveDevice Live(ChainDevice d) => new(d.Id, d.Path, d.ClassId, d.State, d.Bypass);

    private Lane Describe(string id, int index, SampleTrim? box = null)
    {
        var chain = chains.Of(id);
        var active = chain.Active.Select(d => d.Id).ToHashSet();
        bool effects = active.Count > 0, instrument = chain.Instrument is { Bypass: false } i && LaneChain.Installed(i);
        if (instrument) active.Add(chain.Instrument!.Id);
        string? group = TrackGroups.Of(_groups, id)?.Key;
        var bus = group is null ? [] : chains.Of(group).Active.Select(d => d.Id).ToHashSet();
        bool automated = (active.Count > 0 && automation.Devices.ContainsKey(id)) || (bus.Count > 0 && automation.Devices.ContainsKey(group!))
                         || (_mainActive.Count > 0 && automation.Devices.ContainsKey(MainTrack.Id));
        return new Lane(index, chain, instrument, effects || instrument, active, group, bus, box, automated);
    }

    /// <summary>The plug-in parameters a hit sets: its lane's devices', its group's and Main's (null: none automated).</summary>
    private Dictionary<string, double>? Parameters(string id, Lane lane, double time)
    {
        if (!lane.Automated) return null;
        Dictionary<string, double>? values = null;
        void Take(string owner, HashSet<string> active)
        {
            if (active.Count == 0 || !automation.Devices.ContainsKey(owner)) return;
            foreach (var (key, value) in automation.DeviceValuesAt(owner, time))
                if (active.Contains(key[..Math.Max(0, key.IndexOf(':'))])) (values ??= [])[key] = value;
        }
        Take(id, lane.Active);
        if (lane.Bus is { } bus) Take(bus, lane.BusActive);
        Take(MainTrack.Id, _mainActive);
        return values;
    }

    /// <summary>A hit's level: the lane's and Main's volume automation and its velocity step, on osu!'s volume curve (as the export's green lines carry it).</summary>
    internal static float Amplitude(double laneVolume, double mainVolume, double velocityStep) =>
        (float)AudioVolume.ToAmplitude(Math.Clamp(laneVolume / 100 * mainVolume / 100 * velocityStep, 0, 1));

    internal static (float L, float R) Balance(double pan) => ((float)Math.Min(1, 1 - pan), (float)Math.Min(1, 1 + pan));

    private void Drums(List<LiveLane> lanes, List<LiveHit> hits, Dictionary<string, SampleTrim> clips, OsuEndpoints.OsuSettings settings)
    {
        var known = new Dictionary<string, Lane>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in p.Instruments)
        {
            var lane = Describe(id, lanes.Count, clips.GetValueOrDefault(id));
            known.TryAdd(id, lane);
            lanes.Add(new LiveLane(id, [.. lane.Chain.Devices.Where(LaneChain.Installed).Select(Live)],
                                   lane.Chain.Instrument is { } i && LaneChain.Installed(i) ? Live(i) : null, lane.Chain.Note, lane.Chain.LengthSeconds, lane.Bus));
        }
        if (mix.Mode == "original") return;
        var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
        List<DrumHit> all;
        try { all = [.. p.Hits]; }
        catch (InvalidOperationException) { all = [.. p.Hits]; }      // changed while copying: once more
        foreach (var hit in all)
        {
            if (hit.Silent) continue;
            string id = hit.Instrument ?? LaneTypes.SampleLaneOf(hit.Lane);
            if (!known.TryGetValue(id, out var lane)) continue;
            double time = hit.OutputTime;
            AutomationValues own = automation.At(id, time), main = automation.At(MainTrack.Id, time);
            var values = MainTrack.Combine(own, main);
            float volume = Amplitude(own.Volume, main.Volume, OsuEndpoints.Step(hit.Velocity, settings.VelocitySteps));
            var parameters = Parameters(id, lane, time);
            // With devices on the lane, the pan and the volume come after them, as osu! plays the finished file (a limiter must
            // not undo the volume, a stereo reverb is panned whole). Without, each hit carries its own: one ringing keeps it.
            var (left, right) = Balance(values.Pan);
            float gain = lane.OwnChain ? 1 : volume, post = lane.OwnChain ? volume : 1;
            var (voiceL, voiceR) = lane.OwnChain ? (gain, gain) : (gain * left, gain * right);
            var (panL, panR) = lane.OwnChain ? (left, right) : (1f, 1f);
            void Add(string? sample, int start, int end, double step, float level, int fadeIn, int fadeOut) =>
                hits.Add(new(time, lane.Index, sample, start, end, voiceL * level, voiceR * level, step, (float)(lane.Instrument ? lane.Chain.Velocity : hit.Velocity),
                             parameters, PostGain: post, PanL: panL, PanR: panR, FadeIn: fadeIn, FadeOut: fadeOut));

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
                    var (sample, start, end, step, fadeOut) = Sample(file, box, values.Pitch);
                    // A sound that peaks late is cut to its peak by the export (its setting): here the hit starts there too.
                    int cut = settings.TrimLatePeaks && step == 1 ? LiveAudioCache.LateCut(sample, start, end) : 0;
                    Add(sample, start + cut, end, step, box is null ? 1 : (float)Math.Pow(10, box.GainDb / 20), cut > 0 ? Math.Max(1, rate / 2000) : 0, fadeOut);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException
                                           or System.Runtime.InteropServices.COMException) { /* an unreadable sample: the others play */ }
            }
        }
    }

    /// <summary>A sample as it plays: its file, the part of it (frames), its speed, and the fade at a cut end.</summary>
    private (string File, int Start, int End, double Step, int FadeOut) Sample(string file, SampleTrim? box, double pitch)
    {
        bool cut = box is { EndMs: > 0 };
        if (Math.Abs(pitch) > 1e-9 && !Dragging && Worth(file, pitch))
            return (LiveAudioCache.Pitched(file, box, pitch, rate), 0, 0, 1, 0);
        string decoded = Decoded(file, 1);
        int start = box is null ? 0 : (int)Math.Round(Math.Max(0, box.StartMs) / 1000 * rate);
        int end = cut ? Math.Max(start + 1, (int)Math.Round(box!.EndMs / 1000 * rate)) : 0;
        return (decoded, start, end, Math.Pow(2, pitch / 12), cut ? Math.Min(end - start, rate / 500) : 0);
    }

    private bool Worth(string file, double pitch)
    {
        if (!_pitches.TryGetValue(file, out var set)) _pitches[file] = set = [];
        if (!set.Contains(pitch) && set.Count >= MostPitches) return false;
        // Its decoded file is stereo float: 8 bytes a frame.
        if (new FileInfo(Decoded(file, 1)).Length > LongestPitched * rate * 8) return false;
        set.Add(pitch);
        return true;
    }

    private readonly Dictionary<string, string?> _notes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A drum lane's instrument note as the export renders it (null: not rendered yet), one for the lane, or one a hit when its parameters are automated.</summary>
    private string? RenderedNote(string lane, double time)
    {
        bool automated = ChainEndpoints.NoteAutomated(automation, chains, lane);
        if (!automated && _notes.TryGetValue(lane, out var known)) return known;
        string? file = ChainEndpoints.NoteFile(p, null, lane, render: false, time: automated ? time : null, automation: automated ? automation : null);
        if (file is not null && !File.Exists(file))
        {
            if (MissingNotes.Count < 200) MissingNotes.Add(new(lane, automated ? time : null, file));
            file = null;
        }
        if (!automated) _notes[lane] = file;
        return file;
    }

    /// <summary>MIDI tracks: lanes whose instrument plays each note at its own pitch, length and velocity.</summary>
    private void Midi(List<LiveLane> lanes, List<LiveHit> hits, List<LiveTrack> stems)
    {
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            if (Solo is not null && track.Id != Solo) continue;
            if (track.Frozen && Solo is null)
            {
                string frozen = MidiTracks.FrozenPath(p, track.Id), old = MidiTracks.OldFrozenPath(p, track.Id);
                if (File.Exists(frozen)) { Frozen(track, frozen, lanes, hits); continue; }
                // Frozen before its fader, group and Main stayed live: that audio has Main in it, so it joins after Main.
                if (File.Exists(old)) { stems.Add(new LiveTrack($"frozen:{track.Id}", Decoded(old, 1))); continue; }
                // Its audio is gone: the instrument plays.
            }
            var lane = Describe(track.Lane, lanes.Count);
            if (lane.Chain.Instrument is not { } instrument || !LaneChain.Installed(instrument)) continue;
            lanes.Add(new LiveLane(track.Lane, [.. lane.Chain.Devices.Where(LaneChain.Installed).Select(Live)], Live(instrument), Group: lane.Bus));
            if (track.Muted) continue;
            foreach (var n in MidiTracks.Played(track))
            {
                // The track's automation as a lane's: volume and pan after its devices, pitch in whole semitones, and its
                // devices' and instrument's parameter curves; Main's on top.
                AutomationValues own = automation.At(track.Lane, n.Time), main = automation.At(MainTrack.Id, n.Time);
                var values = MainTrack.Combine(own, main);
                var (left, right) = Balance(Solo is null ? values.Pan : own.Pan);
                int pitch = Math.Clamp(n.Pitch + (int)Math.Round(values.Pitch), 0, 127);
                hits.Add(new(n.Time, lane.Index, null, 0, 0, 1, 1, 1, (float)n.Velocity, Parameters(track.Lane, lane, n.Time), pitch, n.Length,
                             PostGain: Amplitude(own.Volume, Solo is null ? main.Volume : 100, 1), PanL: left, PanR: right));
            }
        }
    }

    /// <summary>
    /// A frozen track: its audio on its lane, so its fader, its group's devices and Main work on it as on the instrument.
    /// Main's volume and pan automation, and its group's and Main's automated devices, still follow its notes.
    /// </summary>
    private void Frozen(MidiTrack track, string file, List<LiveLane> lanes, List<LiveHit> hits)
    {
        var lane = Describe(track.Lane, lanes.Count);
        lanes.Add(new LiveLane(track.Lane, [], Group: lane.Bus, Audio: track.Muted ? null : Decoded(file, 1)));
        bool moves = automation.Lanes.ContainsKey(MainTrack.Id) || automation.Pans.ContainsKey(MainTrack.Id);
        lane = lane with { Active = [], Automated = lane.Automated };
        if (track.Muted || (!moves && !lane.Automated)) return;
        foreach (var n in MidiTracks.Played(track))
        {
            AutomationValues own = automation.At(track.Lane, n.Time), main = automation.At(MainTrack.Id, n.Time);
            var (left, right) = Balance(main.Pan);
            hits.Add(new(n.Time, lane.Index, null, 0, 0, 1, 1, 1, 0, Parameters(track.Lane, lane, n.Time),
                         PostGain: Amplitude(own.Volume, main.Volume, 1) / Amplitude(own.Volume, 100, 1), PanL: left, PanR: right));
        }
    }

    private bool Exists(string file) => _exists.TryGetValue(file, out bool known) ? known : _exists[file] = File.Exists(file);

    private string Decoded(string path, double gain) =>
        _decoded.TryGetValue((path, gain), out var known) ? known : _decoded[(path, gain)] = LiveAudioCache.Decoded(path, gain, rate);
}
