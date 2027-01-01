using AHS.Core.Drums;
using AHS.Core.Automation;
using AHS.Osu;

namespace AHS.Server;

/// <summary>
/// Volume, pan and pitch automation per lane (saved as automation.json in the project), and the
/// budget meter: how many distinct sounds each lane's automation makes, and how many custom
/// indices and sample files the osu! export would need for it.
/// </summary>
public static class AutomationEndpoints
{
    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, AutomationFile.DefaultName);

    private static readonly object PanGate = new();

    /// <summary>The project's automation to read (shared, parsed again only when it changed); to change it, <see cref="Change"/>.</summary>
    public static AutomationFile Read(ProjectSession p) => AutomationFile.Shared(PathOf(p));

    /// <summary>
    /// The one way automation.json is changed: read, changed and written under one lock, so two changes at once
    /// (a curve released while a pan box is saved) both stay. <paramref name="change"/> returns whether it changed anything.
    /// </summary>
    public static bool Change(ProjectSession p, Func<AutomationFile, bool> change)
    {
        lock (PanGate)
        {
            var file = AutomationFile.Load(PathOf(p));
            if (!change(file)) return false;
            file.Save(PathOf(p));
            return true;
        }
    }

    /// <summary>A lane's pan knob (-1..1), saved in automation.json: heard live and baked into the export's sounds.</summary>
    public static void SetPan(ProjectSession p, string lane, double pan)
    {
        lock (PanGate)
        {
            var file = AutomationFile.Load(PathOf(p));
            file.SetPan(lane, pan);
            file.Save(PathOf(p));
        }
    }

    public static double PanOf(ProjectSession p, string lane) => Read(p).Pans.GetValueOrDefault(lane);

    /// <summary>Re-enables every overridden curve (Live's Re-Enable Automation button); returns how many.</summary>
    public static int ReenableAll(ProjectSession p)
    {
        lock (PanGate)
        {
            var file = AutomationFile.Load(PathOf(p));
            int n = file.Overridden.Count;
            if (n == 0) return 0;
            file.Overridden.Clear();
            file.Save(PathOf(p));
            return n;
        }
    }

    public static int OverriddenCount(ProjectSession p) => Read(p).Overridden.Count;

    /// <summary>Overrides or re-enables any curve by its override key ("lane/Volume", "lane/deviceId:parameterId").</summary>
    public static void SetOverride(ProjectSession p, string key, bool overridden)
    {
        lock (PanGate)
        {
            var file = AutomationFile.Load(PathOf(p));
            if (file.Overridden.Contains(key) == overridden) return;
            file.SetOverride(key, overridden);
            file.Save(PathOf(p));
        }
    }

    /// <summary>Overrides a lane's curve (a hand on its control) or re-enables it; saved with the project.</summary>
    public static void SetOverride(ProjectSession p, string lane, AutomationParameter parameter, bool overridden)
    {
        lock (PanGate)
        {
            var file = AutomationFile.Load(PathOf(p));
            if (file.IsOverridden(lane, parameter) == overridden) return;
            file.SetOverride(lane, parameter, overridden);
            file.Save(PathOf(p));
        }
    }

    /// <summary>The budget meter (D6): distinct sounds per lane, and what the export would need in all.</summary>
    public static AutomationBudget BudgetOf(ProjectSession p, OsuEndpoints.ExportMutes? mutes = null)
    {
        var automation = Read(p);
        var settings = OsuEndpoints.SettingsOf(p);
        var sounds = new SoundNamer(p, null, []);
        var groups = TrackGroups.Load(p);
        var lanes = p.Lanes.Select(l =>
        {
            var hits = p.Hits.Where(h => !h.Silent && string.Equals(h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), l.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var values = hits.Select(h => Playback.MainTrack.Combine(automation.At(l.Id, h.OutputTime), automation.At(Playback.MainTrack.Id, h.OutputTime))).ToList();
            // Each parameter as it is at the hit, and as it moves while the hit sounds.
            var chain = sounds.Chains.Of(l.Id);
            double seconds = !automation.Devices.ContainsKey(l.Id) ? 0 : chain.Instrument is null ? p.LaneSamples(l.Id).Files.Select(f => sounds.Length(f)).DefaultIfEmpty(0).Max() : chain.LengthSeconds;
            var deviceValues = hits.Select(h => string.Join(';', automation.DeviceMotionAt(l.Id, h.OutputTime, seconds).Select(m => $"{m.Key}={m.Start}:{string.Join(',', m.Moves)}"))).ToList();
            int files = Math.Max(1, p.LaneSamples(l.Id).Files.Count);
            string? group = TrackGroups.Of(groups, l.Id)?.Key;
            return new LaneBudget(l.Id, hits.Count, values.Zip(deviceValues, (v, d) => (v.Pan, v.Pitch, d)).Distinct().Count() * files,
                                  values.Zip(hits, (v, h) => group is null ? v.Volume : v.Volume * (automation.At(group, h.OutputTime).Volume / 100)).Distinct().Count());
        }).ToList();

        var layers = OsuEndpoints.Layers(p, settings, render: false, mutes: mutes);
        var (moments, indices, sampleFiles) = StandardExport.Estimate(layers, levelStepDb: settings.LevelStepDb, strictHitnormals: settings.StrictHitnormals, baseBeatmapPath: OsuEndpoints.BaseMapOf(settings),
            defaultHitnormal: OsuEndpoints.HitnormalOf(p, settings) is { } own && File.Exists(own.Path) ? own : null);
        var warnings = new List<string>();
        if (indices >= 90) warnings.Add($"{indices} custom indices. Stay under 100: Mapping Tools keeps the rest for slider sounds");
        else if (indices >= 60) warnings.Add($"{indices} custom indices, close to the limit of 100");
        foreach (var lane in lanes.Where(l => l.Sounds > 24))
            warnings.Add($"{TrackNames.Of(p, lane.Lane)}: {lane.Sounds} different sounds. A coarser automation step makes fewer files");
        return new AutomationBudget(lanes, moments, indices, sampleFiles, layers.Count, warnings);
    }
}

/// <summary>
/// The project's automation for what is drawn many times a second. The file is looked at when this program has saved it, and after
/// <see cref="Forget"/> (after an undo it may be gone), not each time.
/// </summary>
public sealed class HeldAutomation
{
    private ProjectSession? _project;
    private string _path = "";
    private long _writes;
    private AutomationFile? _file;

    public void Forget() => _file = null;

    /// <summary>To read, as <see cref="AutomationEndpoints.Read"/>'s: the same object for as long as nothing changed.</summary>
    public AutomationFile Of(ProjectSession p)
    {
        if (!ReferenceEquals(p, _project)) (_project, _path, _file) = (p, Path.GetFullPath(AutomationEndpoints.PathOf(p)), null);
        // Counted before the file is read: what is saved meanwhile is read the next time.
        long writes = AHS.Core.IO.AtomicFile.Version(_path);
        if (_file is null || writes != _writes) (_writes, _file) = (writes, AutomationEndpoints.Read(p));
        return _file;
    }
}

/// <summary>One lane's share of the budget: hits, distinct sounds (files), distinct volumes.</summary>
public sealed record LaneBudget(string Lane, int Hits, int Sounds, int Volumes);
/// <summary>What the osu! export would need: hit moments, custom indices, sample files, layers; and what is worth knowing.</summary>
public sealed record AutomationBudget(List<LaneBudget> Lanes, int Moments, int Indices, int SampleFiles, int Layers, List<string> Warnings);
