using HSAssist.Core.Drums;
using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Automation;
using HSAssist.Core.Refinement;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// Volume, pan and pitch automation per lane (saved as automation.json in the project), and the
/// budget meter: how many distinct sounds each lane's automation makes, and how many custom
/// indices and sample files the osu! export would need for it.
/// </summary>
public static class AutomationEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, AutomationFile.DefaultName);

    private static readonly object PanGate = new();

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

    public static double PanOf(ProjectSession p, string lane) => AutomationFile.Load(PathOf(p)).Pans.GetValueOrDefault(lane);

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

    public static int OverriddenCount(ProjectSession p) => AutomationFile.Load(PathOf(p)).Overridden.Count;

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

    private static object View(ProjectSession p) => new
    {
        lanes = AutomationFile.Load(PathOf(p)).Lanes,
        devices = AutomationFile.Load(PathOf(p)).Devices,
        ranges = Enum.GetValues<AutomationParameter>().ToDictionary(x => x.ToString(), x =>
        {
            var (min, max, @default, step) = AutomationFile.Range(x);
            return new { min, max, @default, step };
        }),
        budget = Budget(p),
    };

    /// <summary>The budget meter (D6): distinct sounds per lane, and what the export would need in all.</summary>
    public static AutomationBudget BudgetOf(ProjectSession p) => (AutomationBudget)Budget(p);

    private static object Budget(ProjectSession p)
    {
        var automation = AutomationFile.Load(PathOf(p));
        var settings = OsuEndpoints.SettingsOf(p);
        var lanes = p.Lanes.Select(l =>
        {
            var hits = p.Hits.Where(h => !h.Silent && string.Equals(h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), l.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var values = hits.Select(h => automation.At(l.Id, h.OutputTime)).ToList();
            var deviceValues = hits.Select(h => string.Join(';', automation.DeviceValuesAt(l.Id, h.OutputTime).Select(kv => $"{kv.Key}={kv.Value}"))).ToList();
            int files = Math.Max(1, p.LaneSamples(l.Id).Files.Count);
            return new LaneBudget(l.Id, hits.Count, values.Zip(deviceValues, (v, d) => (v.Pan, v.Pitch, d)).Distinct().Count() * files,
                                  values.Select(v => v.Volume).Distinct().Count());
        }).ToList();

        var layers = OsuEndpoints.Layers(p, settings, render: false);
        var (moments, indices, sampleFiles) = StandardExport.Estimate(layers, volumeTolerance: settings.VolumeTolerance, strictHitnormals: settings.StrictHitnormals);
        var warnings = new List<string>();
        if (indices >= 90) warnings.Add($"{indices} custom indices: Mapping Tools starts slider tick and slide samples at 100");
        else if (indices >= 60) warnings.Add($"{indices} custom indices: getting close to the 100 that slider tick and slide samples start at");
        foreach (var lane in lanes.Where(l => l.Sounds > 24))
            warnings.Add($"{lane.Lane}: {lane.Sounds} distinct sounds; a coarser pan, pitch or plug-in parameter step would need fewer files");
        return new AutomationBudget(lanes, moments, indices, sampleFiles, layers.Count, warnings);
    }
}

/// <summary>One lane's share of the budget: hits, distinct sounds (files), distinct volumes.</summary>
public sealed record LaneBudget(string Lane, int Hits, int Sounds, int Volumes);
/// <summary>What the osu! export would need: hit moments, custom indices, sample files, layers; and warnings.</summary>
public sealed record AutomationBudget(List<LaneBudget> Lanes, int Moments, int Indices, int SampleFiles, int Layers, List<string> Warnings);
