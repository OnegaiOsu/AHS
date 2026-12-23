using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSAssist.Core.Automation;

/// <summary>What an automation lane controls.</summary>
public enum AutomationParameter
{
    /// <summary>Lane level in percent of osu!'s volume scale (5 to 100). Rides on green lines where it can.</summary>
    Volume,
    /// <summary>Stereo position, -1 (left) to 1 (right). Baked into the bounced sample.</summary>
    Pan,
    /// <summary>Pitch in semitones, -12 to 12. Baked into the bounced sample.</summary>
    Pitch,
}

/// <summary>A point of an automation curve.</summary>
/// <param name="Time">Song time in seconds (as the editor plays it).</param>
/// <param name="Value">The parameter's value at that time.</param>
/// <param name="Hold">Keep this value until the next point (a step); otherwise slide linearly to it.</param>
public sealed record AutomationPoint(double Time, double Value, bool Hold = false);

/// <summary>One parameter's curve on one lane, and the step its values are rounded to before export.</summary>
public sealed record AutomationCurve(IReadOnlyList<AutomationPoint> Points, double Step);

/// <summary>
/// A plug-in parameter's curve on a lane (normalised 0..1, as VST3 parameters are), with the step its
/// values are rounded to: every distinct value is another rendered file, which the step keeps in check.
/// </summary>
public sealed record DeviceCurve(IReadOnlyList<AutomationPoint> Points, double Step, string Label, double Default);

/// <summary>The values a hit takes from its lane's automation.</summary>
public sealed record AutomationValues(double Volume, double Pan, double Pitch)
{
    public static readonly AutomationValues Neutral = new(100, 0, 0);
    public bool NeutralSound => Math.Abs(Pan) < 1e-9 && Math.Abs(Pitch) < 1e-9;
}

/// <summary>
/// Volume, pan and pitch automation per lane. osu! plays whole files, so a hit takes the curve's
/// value at its start, rounded to the curve's step; every distinct pan and pitch is a separate
/// bounced file, which is what the step keeps in check.
/// </summary>
public sealed class AutomationFile
{
    public const string DefaultName = "automation.json";

    /// <summary>Lane id to its curves.</summary>
    public Dictionary<string, Dictionary<AutomationParameter, AutomationCurve>> Lanes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lane id to its pan knob (-1 left to 1 right; Live's 50L..50R), added to its pan curve.</summary>
    public Dictionary<string, double> Pans { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Curves the user overrode by hand ("lane/Volume"), as Live does when an automated control is
    /// moved: kept, but not played or exported until re-enabled.
    /// </summary>
    public HashSet<string> Overridden { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string KeyOf(string lane, AutomationParameter parameter) => $"{lane}/{parameter}";

    /// <summary>A plug-in or built-in parameter's override key: "lane/deviceId:parameterId".</summary>
    public static string DeviceKeyOf(string lane, string deviceKey) => $"{lane}/{deviceKey}";

    public bool HasDevice(string lane, string deviceKey) => Devices.TryGetValue(lane, out var c) && c.ContainsKey(deviceKey);

    /// <summary>Overrides (true) or re-enables (false) any curve by its override key.</summary>
    public void SetOverride(string key, bool overridden)
    {
        if (overridden) Overridden.Add(key); else Overridden.Remove(key);
    }

    /// <summary>Whether a lane has a curve for this parameter (overridden or not).</summary>
    public bool Has(string lane, AutomationParameter parameter) => Lanes.TryGetValue(lane, out var c) && c.ContainsKey(parameter);

    public bool IsOverridden(string lane, AutomationParameter parameter) => Overridden.Contains(KeyOf(lane, parameter));

    /// <summary>Overrides a curve (true) or re-enables it (false).</summary>
    public void SetOverride(string lane, AutomationParameter parameter, bool overridden)
    {
        if (overridden) Overridden.Add(KeyOf(lane, parameter)); else Overridden.Remove(KeyOf(lane, parameter));
    }

    /// <summary>Lane id to its plug-in parameter curves, by "deviceId:parameterId".</summary>
    public Dictionary<string, Dictionary<string, DeviceCurve>> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The default step of a plug-in parameter curve: nine values from 0 to 1.</summary>
    public const double DefaultDeviceStep = 0.125;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static (double Min, double Max, double Default, double Step) Range(AutomationParameter parameter) => parameter switch
    {
        AutomationParameter.Volume => (5, 100, 100, 0),     // unquantised: volume rides on green lines
        AutomationParameter.Pan => (-1, 1, 0, 0.5),         // five positions
        AutomationParameter.Pitch => (-12, 12, 0, 1),       // whole semitones
        _ => throw new ArgumentOutOfRangeException(nameof(parameter)),
    };

    private static readonly HSAssist.Core.IO.FileCache<AutomationFile> Files = new(Load);

    /// <summary>The file as it is now, parsed again only when it changed. Shared: to read, never to change (that is <see cref="Load"/>'s).</summary>
    public static AutomationFile Shared(string path) => Files.Get(path);

    /// <summary>A copy that a change to this one does not reach (points are never changed in place, so they are shared).</summary>
    public AutomationFile Copy() => new()
    {
        Lanes = Lanes.ToDictionary(kv => kv.Key, kv => new Dictionary<AutomationParameter, AutomationCurve>(kv.Value), StringComparer.OrdinalIgnoreCase),
        Devices = Devices.ToDictionary(kv => kv.Key, kv => new Dictionary<string, DeviceCurve>(kv.Value), StringComparer.OrdinalIgnoreCase),
        Pans = new(Pans, StringComparer.OrdinalIgnoreCase),
        Overridden = new(Overridden, StringComparer.OrdinalIgnoreCase),
    };

    public static AutomationFile Load(string path)
    {
        if (!File.Exists(path)) return new AutomationFile();
        var file = JsonSerializer.Deserialize<AutomationFile>(HSAssist.Core.IO.AtomicFile.ReadAllText(path), Json) ?? new AutomationFile();
        file.Lanes = new Dictionary<string, Dictionary<AutomationParameter, AutomationCurve>>(file.Lanes, StringComparer.OrdinalIgnoreCase);
        file.Devices = new Dictionary<string, Dictionary<string, DeviceCurve>>(file.Devices ?? [], StringComparer.OrdinalIgnoreCase);
        file.Pans = new Dictionary<string, double>(file.Pans ?? [], StringComparer.OrdinalIgnoreCase);
        file.Overridden = new HashSet<string>(file.Overridden ?? [], StringComparer.OrdinalIgnoreCase);
        return file;
    }

    /// <summary>Written whole to a temporary file and moved over the old one, so a crash mid-write never leaves half a file.</summary>
    public void Save(string path) => HSAssist.Core.IO.AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));

    /// <summary>Sets or (with no points) clears one curve.</summary>
    public void Set(string lane, AutomationParameter parameter, AutomationCurve curve)
    {
        var (min, max, _, _) = Range(parameter);
        var points = curve.Points
            .Where(p => double.IsFinite(p.Time) && double.IsFinite(p.Value))
            .Select(p => p with { Value = Math.Clamp(p.Value, min, max) })
            .OrderBy(p => p.Time).ToList();
        if (!Lanes.TryGetValue(lane, out var curves)) Lanes[lane] = curves = [];
        if (points.Count == 0) curves.Remove(parameter);
        else curves[parameter] = new AutomationCurve(points, Math.Max(0, double.IsFinite(curve.Step) ? curve.Step : 0));
        if (curves.Count == 0) Lanes.Remove(lane);
    }

    /// <summary>Sets or (with no points) clears a plug-in parameter's curve.</summary>
    public void SetDevice(string lane, string key, DeviceCurve curve)
    {
        var points = curve.Points
            .Where(p => double.IsFinite(p.Time) && double.IsFinite(p.Value))
            .Select(p => p with { Value = Math.Clamp(p.Value, 0, 1) })
            .OrderBy(p => p.Time).ToList();
        if (!Devices.TryGetValue(lane, out var curves)) Devices[lane] = curves = [];
        if (points.Count == 0) curves.Remove(key);
        else curves[key] = curve with { Points = points, Step = Math.Clamp(double.IsFinite(curve.Step) ? curve.Step : DefaultDeviceStep, 0, 1), Default = Math.Clamp(curve.Default, 0, 1) };
        if (curves.Count == 0) Devices.Remove(lane);
    }

    /// <summary>
    /// The plug-in parameter values a lane's hit at <paramref name="time"/> takes, by
    /// "deviceId:parameterId", each rounded to its curve's step (empty when the lane has none).
    /// </summary>
    public SortedDictionary<string, double> DeviceValuesAt(string lane, double time)
    {
        var values = new SortedDictionary<string, double>(StringComparer.Ordinal);
        if (!Devices.TryGetValue(lane, out var curves)) return values;
        foreach (var (key, curve) in curves)
        {
            if (Overridden.Contains(DeviceKeyOf(lane, key))) continue;     // a hand on its control: the device's own setting plays
            double raw = Evaluate(new AutomationCurve(curve.Points, curve.Step), time, curve.Default);
            double rounded = curve.Step > 0 ? Math.Round(raw / curve.Step) * curve.Step : raw;
            values[key] = Math.Round(Math.Clamp(rounded, 0, 1), 6);
        }
        return values;
    }

    /// <summary>
    /// The automation of one device parameter ("deviceId:parameterId") of a lane during a span: its value
    /// at each step of <paramref name="resolution"/> seconds from <paramref name="start"/>, rounded as
    /// <see cref="DeviceValuesAt"/> rounds, kept only where it changes (times after <paramref name="start"/>).
    /// Empty when the lane has no such curve (or a hand on its control overrides it).
    /// </summary>
    public List<(double Seconds, double Value)> DeviceSpan(string lane, string key, double start, double seconds, double resolution = 0.01)
    {
        var span = new List<(double, double)>();
        if (!Devices.TryGetValue(lane, out var curves) || !curves.TryGetValue(key, out var curve) || Overridden.Contains(DeviceKeyOf(lane, key))) return span;
        var asCurve = new AutomationCurve(curve.Points, curve.Step);
        int steps = Math.Max(0, (int)Math.Ceiling(seconds / Math.Max(1e-3, resolution)));
        double last = double.NaN;
        for (int i = 0; i <= steps; i++)
        {
            double t = i * resolution;
            double raw = Evaluate(asCurve, start + t, curve.Default);
            double rounded = Math.Round(Math.Clamp(curve.Step > 0 ? Math.Round(raw / curve.Step) * curve.Step : raw, 0, 1), 6);
            if (rounded == last) continue;
            last = rounded;
            span.Add((Math.Round(t, 4), rounded));
        }
        return span;
    }

    /// <summary>
    /// A lane's volume, pan and pitch at <paramref name="time"/>, each rounded to its step; the lane's
    /// pan knob is added to its pan curve.
    /// </summary>
    public AutomationValues At(string lane, double time)
    {
        double knob = Pans.TryGetValue(lane, out double k) ? k : 0;
        if (!Lanes.TryGetValue(lane, out var curves)) return knob == 0 ? AutomationValues.Neutral : AutomationValues.Neutral with { Pan = knob };
        double Value(AutomationParameter p) =>
            curves.TryGetValue(p, out var curve) && !Overridden.Contains(KeyOf(lane, p)) ? Quantise(Evaluate(curve, time, Range(p).Default), curve.Step, p) : Range(p).Default;
        return new AutomationValues(Value(AutomationParameter.Volume), Math.Clamp(Value(AutomationParameter.Pan) + knob, -1, 1), Value(AutomationParameter.Pitch));
    }

    /// <summary>A lane's pan knob (-1..1, rounded to Live's 1/50 steps; 0 removes it).</summary>
    public void SetPan(string lane, double pan)
    {
        pan = Math.Round(Math.Clamp(double.IsFinite(pan) ? pan : 0, -1, 1) * 50) / 50;
        if (pan == 0) Pans.Remove(lane); else Pans[lane] = pan;
    }

    /// <summary>The curve's raw value at a time: held before the first and after the last point.</summary>
    public static double Evaluate(AutomationCurve curve, double time, double fallback)
    {
        var points = curve.Points;
        if (points.Count == 0) return fallback;
        if (time <= points[0].Time) return points[0].Value;
        if (time >= points[^1].Time) return points[^1].Value;
        // The first point at or after the time (points are in time order; a drawn curve has thousands, a song thousands of hits).
        int lo = 0, hi = points.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Time < time) lo = mid; else hi = mid;
        }
        var a = points[hi - 1];
        var b = points[hi];
        if (a.Hold || b.Time <= a.Time) return a.Value;
        return a.Value + (b.Value - a.Value) * (time - a.Time) / (b.Time - a.Time);
    }

    public static double Quantise(double value, double step, AutomationParameter parameter)
    {
        var (min, max, _, _) = Range(parameter);
        double rounded = step > 0 ? Math.Round(value / step) * step : value;
        return Math.Round(Math.Clamp(rounded, min, max), 6);
    }
}
