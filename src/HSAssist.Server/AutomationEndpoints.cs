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

    public static void MapAutomation(this RouteGroupBuilder api)
    {
        api.MapGet("/automation", (AppState s) => s.Session is not { } p ? Results.NotFound() : Results.Json(View(p), Json));

        api.MapPut("/automation/{lane}/{parameter}", async (AppState s, string lane, string parameter, HttpRequest http) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            if (!Enum.TryParse<AutomationParameter>(parameter, ignoreCase: true, out var which))
                return Results.BadRequest(new { error = $"No automation parameter {parameter}." });
            if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"No lane {lane}." });
            var curve = await JsonSerializer.DeserializeAsync<AutomationCurve>(http.Body, Json);
            if (curve is null) return Results.BadRequest(new { error = "No curve sent." });
            var file = AutomationFile.Load(PathOf(p));
            file.Set(lane, which, curve);
            file.Save(PathOf(p));
            return Results.Json(View(p), Json);
        });

        // A plug-in parameter's curve on a lane; key is "deviceId:parameterId", values normalised 0..1.
        api.MapPut("/automation/{lane}/device/{key}", async (AppState s, string lane, string key, HttpRequest http) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) return Results.BadRequest(new { error = $"No lane {lane}." });
            if (key.Split(':') is not [var device, var parameter] || device.Length == 0 || !uint.TryParse(parameter, out _))
                return Results.BadRequest(new { error = "The key is deviceId:parameterId." });
            var curve = await JsonSerializer.DeserializeAsync<DeviceCurve>(http.Body, Json);
            if (curve is null) return Results.BadRequest(new { error = "No curve sent." });
            var file = AutomationFile.Load(PathOf(p));
            file.SetDevice(lane, key, curve);
            file.Save(PathOf(p));
            return Results.Json(View(p), Json);
        });

        api.MapGet("/automation/budget", (AppState s) => s.Session is not { } p ? Results.NotFound() : Results.Json(Budget(p), Json));
    }

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, AutomationFile.DefaultName);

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
        var (moments, indices, sampleFiles) = StandardExport.Estimate(layers);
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
