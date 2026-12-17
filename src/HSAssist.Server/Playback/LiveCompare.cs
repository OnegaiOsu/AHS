using HSAssist.Core.Drums;
using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Refinement;
using HSAssist.Osu;
using HSAssist.Plugins;

namespace HSAssist.Server.Playback;

/// <summary>
/// The live versus export check: one stretch of the song, lane by lane, played the live way (the
/// lane's hits through one live chain, in the host's offline engine) and the export way (each hit's
/// own rendered file, as osu! plays it), with the same hit gains. Reports each lane's level both ways
/// and how far apart they are (the difference signal, in dB under the export's level).
/// </summary>
public static class LiveCompare
{

    public sealed record LaneResult(string Lane, int Hits, double LiveDb, double ExportDb, double LevelDifferenceDb, double ResidualDb);

    private const int Rate = 48000;

    public static List<LaneResult> Compare(ProjectSession p, PluginService plugins, double start, double seconds)
    {
        var notes = new List<ApplyWarning>();
        var sounds = new SoundNamer(p, plugins, notes);
        var chains = ChainEndpoints.Load(p);
        var groups = TrackGroups.Load(p);
        LiveDevice Live(ChainDevice d) => new(d.Id, d.Path, d.ClassId, d.State, d.Bypass);
        var automation = sounds.Automation;
        var clips = sounds.Clips;
        string folder = Path.Combine(OsuEndpoints.WorkFolder(p), "compare");
        Directory.CreateDirectory(folder);
        var results = new List<LaneResult>();
        var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
        foreach (string lane in p.Instruments)
        {
            // Hits that start in the window, plus a second before (their tails reach into it).
            var hits = p.Hits.Where(h => !h.Silent && (h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane)).Equals(lane, StringComparison.OrdinalIgnoreCase)
                                         && h.OutputTime >= start - 1 && h.OutputTime < start + seconds).ToList();
            if (hits.Count == 0) continue;
            var chain = chains.Of(lane);
            var group = TrackGroups.Of(groups, lane);
            string? note = ChainEndpoints.NoteFile(p, plugins, lane, render: true, notes);
            var box = clips.GetValueOrDefault(lane);
            int frames = (int)(seconds * Rate);
            var exportL = new float[frames]; var exportR = new float[frames];
            var liveHits = new List<LiveHit>();
            foreach (var h in hits)
            {
                var values = automation.At(lane, h.OutputTime);
                float gain = (float)(0.25 + 0.75 * h.Velocity) * (float)(0.995 * Math.Pow(values.Volume / 100, 1.5) + 0.005);
                float left = (float)Math.Min(1, 1 - values.Pan), right = (float)Math.Min(1, 1 + values.Pan);
                var files = note is not null ? [note] : MixRenderer.SamplesFor(h, lane, FilesOf);
                foreach (string file in files)
                {
                    // Export: the hit's own file (box, pitch, chain, pan baked), at the hit's gain.
                    var rendered = AudioFile.Read(sounds.Render(lane, file, values, box, h.OutputTime));
                    if (rendered.SampleRate != Rate) rendered = Resampler.Resample(rendered, Rate);
                    var stereo = rendered.ToStereo();
                    int at = (int)Math.Round((h.OutputTime - start) * Rate);
                    for (int i = 0; i < stereo.Length; i++)
                    {
                        int k = at + i;
                        if (k < 0) continue;
                        if (k >= frames) break;
                        exportL[k] += stereo.Channels[0][i] * gain; exportR[k] += stereo.Channels[1][i] * gain;
                    }
                }
                // Live: the same hit into the lane's chain (pan before the chain, as live plays it).
                var activeIds = chain.Active.Select(d => d.Id).ToHashSet();
                var mainIds = chains.Of(MainTrack.Id).Active.Select(d => d.Id).ToHashSet();
                var parameters = automation.DeviceValuesAt(lane, h.OutputTime).Where(kv => activeIds.Contains(kv.Key.Split(':')[0]))
                    .Concat(automation.DeviceValuesAt(MainTrack.Id, h.OutputTime).Where(kv => mainIds.Contains(kv.Key.Split(':')[0]))).ToDictionary(kv => kv.Key, kv => kv.Value);
                double step = Math.Pow(2, values.Pitch / 12);
                if (chain.Instrument is { Bypass: false } && note is not null)
                    liveHits.Add(new(h.OutputTime, 0, null, 0, 0, gain * left, gain * right, step, (float)chain.Velocity, parameters));
                else
                    foreach (string file in files)
                    {
                        string decoded = Decoded(folder, file);
                        int s0 = box is null ? 0 : (int)(Math.Max(0, box.StartMs) / 1000 * Rate), e0 = box is null || box.EndMs <= 0 ? 0 : (int)(box.EndMs / 1000 * Rate);
                        float g = gain * (box is null ? 1 : (float)Math.Pow(10, box.GainDb / 20));
                        liveHits.Add(new(h.OutputTime, 0, decoded, s0, e0, g * left, g * right, step, (float)h.Velocity, parameters));
                    }
            }
            var devices = chain.Devices.Where(d => LaneChain.Installed(d)).Select(d => new LiveDevice(d.Id, d.Path, d.ClassId, d.State, d.Bypass)).ToList();
            var instrument = chain.Instrument is { } inst && LaneChain.Installed(inst) ? new LiveDevice(inst.Id, inst.Path, inst.ClassId, inst.State, inst.Bypass) : null;
            // The lane as playback has it: its devices, its group's (a bus when it has devices), then Main's on the sum.
            var groupDevices = group is null ? [] : chains.Of(group.Key).Devices.Where(d => LaneChain.Installed(d)).Select(Live).ToList();
            var liveGroups = group is null ? null : new List<LiveGroup> { new(group.Key, groupDevices) };
            var mainDevices = chains.Of(MainTrack.Id).Devices.Where(d => LaneChain.Installed(d)).Select(Live).ToList();
            var arrangement = new LiveArrangement(null, [], [new LiveLane(lane, devices, instrument, chain.Note, chain.LengthSeconds, group?.Key)], liveHits, [], 4, start + seconds + 1,
                                                  liveGroups, new LiveGroup(MainTrack.Id, mainDevices));
            string liveFile = Path.Combine(folder, $"live-{string.Concat(lane.Where(char.IsLetterOrDigit))}.wav");
            // The live side starts a second early so plug-ins and tails are in the state they would be.
            double lead = Math.Min(1, start);
            plugins.Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(arrangement, new LiveMix(1, 0, 1, [], new() { [lane] = 1, [group?.Key ?? "-"] = 1 }, [], null, false),
                start - lead, seconds + lead, liveFile), TimeSpan.FromSeconds(300)).GetAwaiter().GetResult();
            var live = AudioFile.Read(liveFile).ToStereo();
            int skip = (int)(lead * Rate);
            double sumLive = 0, sumExport = 0, sumDiff = 0;
            for (int k = 0; k < frames && skip + k < live.Length; k++)
            {
                for (int c = 0; c < 2; c++)
                {
                    double l = live.Channels[c][skip + k], x = c == 0 ? exportL[k] : exportR[k];
                    sumLive += l * l; sumExport += x * x; sumDiff += (l - x) * (l - x);
                }
            }
            double Db(double sum) => sum <= 0 ? -200 : 10 * Math.Log10(sum / (2.0 * frames));
            double liveDb = Db(sumLive), exportDb = Db(sumExport);
            results.Add(new(lane, hits.Count, Math.Round(liveDb, 1), Math.Round(exportDb, 1), Math.Round(liveDb - exportDb, 1),
                            Math.Round(sumExport > 0 ? 10 * Math.Log10(sumDiff / sumExport) : -200, 1)));
        }
        return results;
    }

    private static string Decoded(string folder, string path)
    {
        var info = new FileInfo(path);
        string name = $"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..16]}.wav";
        string file = Path.Combine(folder, name);
        if (File.Exists(file)) return file;
        var audio = AudioFile.Read(path);
        if (audio.SampleRate != Rate) audio = Resampler.Resample(audio, Rate);
        AudioFile.WriteWav(file, audio.ToStereo());
        return file;
    }
}
