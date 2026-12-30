using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Osu;
using HSAssist.Plugins;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop.AppCheck;

/// <summary>
/// The live versus export check: one stretch of the song, track by track, played the live way (the arrangement
/// playback is sent, that track alone, in the host's offline engine) and the export way (each hit's own rendered file, as osu!
/// plays it), each with its own faders. Reports each track's level both ways and how far apart they are
/// (the difference signal, in dB under the export's level).
/// </summary>
internal static class LiveCompare
{
    public sealed record LaneResult(string Lane, int Hits, double LiveDb, double ExportDb, double LevelDifferenceDb, double ResidualDb);

    /// <param name="only">This track only (null: all of them).</param>
    public static List<LaneResult> Compare(ProjectSession p, PluginService plugins, double start, double seconds, string? only = null)
    {
        int rate = ChainEndpoints.Rules().Rate;
        var notes = new List<ApplyWarning>();
        var groups = TrackGroups.Load(p);
        var sounds = new SoundNamer(p, plugins, notes);
        var settings = OsuEndpoints.SettingsOf(p);
        var sums = new BusSums(p, plugins, sounds, settings, render: true, notes);
        string folder = Path.Combine(OsuEndpoints.WorkFolder(p), "compare");
        Directory.CreateDirectory(folder);
        bool Within(double time) => time >= start - 1 && time < start + seconds;        // a second before: tails reach into the stretch
        bool Asked(string lane) => only is null || only.Equals(lane, StringComparison.OrdinalIgnoreCase);
        // The export's side first: it renders the notes the live side plays as files (a drum lane's pitched instrument).
        var exported = new List<(string Lane, int Hits, float[] Left, float[] Right)>();
        foreach (string lane in p.Instruments.Where(Asked))
        {
            var hits = p.Hits.Where(h => !h.Silent && (h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane)).Equals(lane, StringComparison.OrdinalIgnoreCase) && Within(h.OutputTime)).ToList();
            if (hits.Count > 0) Export(lane, hits.Count, (namer, _) => OsuEndpoints.DrumSounds(p, namer, lane, hits, render: true, plugins, notes));
        }
        foreach (var track in MidiTracks.Read(p).Tracks.Where(t => !t.Muted && Asked(t.Lane)))
        {
            if (sounds.Chains.Of(track.Lane).Instrument is not { Bypass: false } instrument || !LaneChain.Installed(instrument)) continue;
            var played = MidiTracks.Played(track).Where(n => Within(n.Time)).ToList();
            if (played.Count > 0) Export(track.Lane, played.Count, (namer, _) => OsuEndpoints.MidiSounds(p, namer, track, instrument, played, render: true, plugins, notes));
        }

        void Export(string lane, int count, Func<SoundNamer, bool, IEnumerable<OsuEndpoints.PlacedSound>> render)
        {
            var placed = sums.Combine(OsuEndpoints.Placed(p, sounds, sums, lane, lane, OsuEndpoints.SlotFor(p, settings, lane), 0, groups, render));
            int frames = (int)(seconds * rate);
            var left = new float[frames]; var right = new float[frames];
            var files = new Dictionary<string, AudioBuffer>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in placed)
            {
                if (!files.TryGetValue(x.File, out var audio))
                {
                    audio = AudioFile.Read(x.File);
                    // As the export writes it: a late peak comes forward.
                    if (settings.TrimLatePeaks && SampleChecks.LateCut(audio) > 0) audio = SampleChecks.TrimToPeak(audio);
                    files[x.File] = audio = Resampler.Resample(audio, rate).ToStereo();
                }
                float gain = (float)(x.Volume * x.Slot.Sound.Level());
                int at = (int)Math.Round((x.Time - start) * rate);
                for (int i = Math.Max(0, -at); i < audio.Length && at + i < frames; i++)
                {
                    left[at + i] += audio.Channels[0][i] * gain;
                    right[at + i] += audio.Channels[1][i] * gain;
                }
            }
            exported.Add((lane, count, left, right));
        }

        // The arrangement playback plays, once for all the tracks.
        var mix = new MixState("pattern", null, false, 1, 0, 1, [], [], [], null);
        var whole = new ArrangementBuilder(p, mix, rate, sounds.Chains, sounds.Automation).Build();
        var results = new List<LaneResult>();
        // The boxes as playback has them (position squared); Global is a listening level.
        var levels = (p.Refine.Levels ?? []).ToDictionary(kv => kv.Key, kv => kv.Value * kv.Value, StringComparer.OrdinalIgnoreCase);
        double pattern = levels.GetValueOrDefault(MainTrack.Id, 1);
        foreach (var (lane, count, left, right) in exported)
        {
            int index = whole.Lanes.FindIndex(l => l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase));
            if (index < 0) continue;
            var own = whole.Lanes[index];
            var arrangement = whole with
            {
                Stems = [], Lanes = [own], Beats = [],
                Hits = [.. whole.Hits.Where(h => h.Lane == index && Within(h.Time)).Select(h => h with { Lane = 0 })],
                Groups = [.. (whole.Groups ?? []).Where(g => g.Id == own.Group)],
                Fill = null,            // of all the lanes together
            };
            string liveFile = Path.Combine(folder, $"live-{string.Concat(lane.Where(char.IsLetterOrDigit))}.wav");
            // The live side starts a second early so plug-ins and tails are in the state they would be. No limiter: the files have none.
            double lead = Math.Min(1, start);
            plugins.Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(arrangement, new LiveMix(1, 0, pattern, [], levels, [], null, false, Limit: false),
                start - lead, seconds + lead, liveFile, SampleRate: rate), TimeSpan.FromSeconds(300)).GetAwaiter().GetResult();
            var live = AudioFile.Read(liveFile).ToStereo();
            int skip = (int)(lead * rate);
            double sumLive = 0, sumExport = 0, sumDiff = 0;
            for (int k = 0; k < left.Length && skip + k < live.Length; k++)
                for (int c = 0; c < 2; c++)
                {
                    double l = live.Channels[c][skip + k], x = c == 0 ? left[k] : right[k];
                    sumLive += l * l; sumExport += x * x; sumDiff += (l - x) * (l - x);
                }
            double Db(double sum) => sum <= 0 ? -200 : 10 * Math.Log10(sum / (2.0 * left.Length));
            double liveDb = Db(sumLive), exportDb = Db(sumExport);
            results.Add(new(lane, count, Math.Round(liveDb, 1), Math.Round(exportDb, 1), Math.Round(liveDb - exportDb, 1),
                            Math.Round(sumExport > 0 ? 10 * Math.Log10(sumDiff / sumExport) : -200, 1)));
        }
        return results;
    }
}
