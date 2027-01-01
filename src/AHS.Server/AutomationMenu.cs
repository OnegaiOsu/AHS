using System.Globalization;
using AHS.Core.Automation;
using AHS.Core.Effects;
using AHS.Osu.Effects;
using AHS.Plugins;

namespace AHS.Server;

/// <summary>A device in a track's automation menu: the mixer, its instrument or a device of its chain.</summary>
/// <param name="Id">The device's id (<see cref="AutomationMenu.Mixer"/>: the mixer).</param>
/// <param name="Automated">One of its controls has a curve on the track.</param>
/// <param name="Gone">No longer in the chain: listed only because its curves still are.</param>
public sealed record MenuDevice(string Id, string Name, bool Automated, bool Gone = false);

/// <summary>A control in a track's automation menu.</summary>
/// <param name="Device">The <see cref="MenuDevice.Id"/> it belongs to.</param>
/// <param name="Mixer">Which mixer control it is (null: a device's).</param>
/// <param name="Key">The device curve's key, "deviceId:parameterId" (null: the mixer's).</param>
/// <param name="Overridden">It has a curve, but a hand on the control wins.</param>
public sealed record MenuControl(string Device, string DeviceName, string Name, AutomationParameter? Mixer, string? Key, bool Automated, bool Overridden)
{
    /// <summary>Its name in the list of automated controls, where devices are mixed.</summary>
    public string FullName => $"{DeviceName}: {Name}";
    /// <summary>What tells controls of one track apart: the curve's key, or the mixer control's name.</summary>
    public string Id => Key ?? Mixer.ToString()!;
}

/// <summary>
/// What a track's automation menus hold and do, as Live's: devices, their controls, the automated ones of all devices in
/// one list, and clearing one envelope, a device's or the track's. No UI, so it can be checked on its own.
/// </summary>
public static class AutomationMenu
{
    public const string Mixer = "mixer";

    public static bool IsGroup(string lane) => lane.StartsWith("group:", StringComparison.Ordinal);

    /// <summary>Whether a track has this control: a group has a volume, and no pan or pitch.</summary>
    public static bool Has(string lane, AutomationParameter mixer) => mixer == AutomationParameter.Volume || !IsGroup(lane);

    /// <summary>The device a curve's key belongs to.</summary>
    public static string DeviceOf(string key) => key.IndexOf(':') is > 0 and var at ? key[..at] : key;

    /// <summary>A track's instrument and its devices, in their order.</summary>
    internal static IEnumerable<ChainDevice> All(LaneChain chain) => chain.Instrument is { } i ? chain.Devices.Prepend(i) : chain.Devices;

    /// <summary>The mixer, then the track's instrument and devices in their order, then removed devices that left curves behind.</summary>
    public static List<MenuDevice> Devices(AutomationFile file, LaneChain chain, string lane)
    {
        var curves = file.Devices.GetValueOrDefault(lane);
        bool Has(string id) => curves?.Keys.Any(k => DeviceOf(k) == id) == true;
        var list = new List<MenuDevice> { new(Mixer, "Mixer", file.Lanes.GetValueOrDefault(lane) is { Count: > 0 }) };
        var all = All(chain).ToList();
        var counted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in all)
        {
            // Two of a kind are told apart by their place: "Utility", "Utility 2".
            int n = counted[d.Name] = counted.GetValueOrDefault(d.Name) + 1;
            list.Add(new(d.Id, n == 1 ? d.Name : $"{d.Name} {n}", Has(d.Id)));
        }
        foreach (var left in (curves ?? []).GroupBy(c => DeviceOf(c.Key)).Where(g => all.All(d => d.Id != g.Key)))
            list.Add(new(left.Key, $"{Split(left.First().Value.Label).Device ?? "Device"} (deleted)", true, Gone: true));
        return list;
    }

    /// <summary>A saved curve's label ("Pro-Q 3: Band 1 Gain") as its device and its control.</summary>
    private static (string? Device, string Control) Split(string label) =>
        label.IndexOf(": ", StringComparison.Ordinal) is > 0 and var at ? (label[..at], label[(at + 2)..]) : (null, label);

    /// <summary>
    /// One device's controls. A plug-in's come from the plug-in host (<paramref name="known"/>, null while they are not
    /// there yet): until then those with a curve and those turned by hand (<paramref name="turned"/>: key and label).
    /// </summary>
    public static List<MenuControl> Controls(AutomationFile file, LaneChain chain, string lane, string device,
                                             IReadOnlyList<ParameterInfo>? known = null, IEnumerable<(string Key, string Label)>? turned = null)
    {
        string name = Devices(file, chain, lane).FirstOrDefault(d => d.Id == device)?.Name ?? device;
        if (device == Mixer)
            return [.. Enum.GetValues<AutomationParameter>().Where(x => Has(lane, x)).Select(x => new MenuControl(Mixer, name, x.ToString(), x, null, file.Has(lane, x), file.Has(lane, x) && file.IsOverridden(lane, x)))];
        var curves = file.Devices.GetValueOrDefault(lane) ?? [];
        var list = new List<MenuControl>();
        void Add(string key, string control)
        {
            if (list.Any(c => c.Key == key)) return;
            bool has = curves.ContainsKey(key);
            list.Add(new(device, name, control, null, key, has, has && file.Overridden.Contains(AutomationFile.DeviceKeyOf(lane, key))));
        }
        var found = All(chain).FirstOrDefault(d => d.Id == device);
        if (found is not null && LaneChain.IsNative(found)) foreach (var x in NativeDevices.Parameters(found.Path)) Add($"{device}:{x.Id}", x.Title);
        else if (known is not null)
        {
            // Not Add: a synth has thousands, each with an id of its own.
            foreach (var x in known.Where(x => x.Automatable || curves.ContainsKey($"{device}:{x.Id}")))
            {
                string key = $"{device}:{x.Id}";
                bool has = curves.ContainsKey(key);
                list.Add(new(device, name, x.Title, null, key, has, has && file.Overridden.Contains(AutomationFile.DeviceKeyOf(lane, key))));
            }
        }
        foreach (var (key, curve) in curves) if (DeviceOf(key) == device) Add(key, Split(curve.Label).Control);
        foreach (var (key, label) in turned ?? []) if (DeviceOf(key) == device) Add(key, Split(label).Control);
        return list;
    }

    /// <summary>A parameter is away from its default (by more than rounding; a switch or a list, by a step).</summary>
    public static bool Changed(ParameterInfo x) => Math.Abs(x.Value - x.Default) > (x.StepCount is > 0 and < 1000 ? 0.5 / x.StepCount : 0.0005);

    /// <summary>
    /// What an unfolded plug-in lists, as Live: what the search finds among all of them, everything with <paramref name="showAll"/>,
    /// else what is changed from its default or automated. Those stay listed while the card is unfolded (<paramref name="kept"/>, in
    /// the order they came), also when they return to their default: a row does not go from under the mouse.
    /// </summary>
    public static List<ParameterInfo> Listed(IReadOnlyList<ParameterInfo> all, string search, bool showAll, Func<ParameterInfo, bool> automated, List<uint> kept)
    {
        var there = kept.ToHashSet();
        foreach (var x in all) if ((Changed(x) || automated(x)) && there.Add(x.Id)) kept.Add(x.Id);
        var words = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0) return [.. all.Where(x => words.All(w => Matches(x.Title, w)))];
        if (showAll) return [.. all];
        var byId = all.Where(x => there.Contains(x.Id)).ToDictionary(x => x.Id);
        return [.. kept.Where(byId.ContainsKey).Select(id => byId[id])];
    }

    /// <summary>
    /// What the control chooser lists of a plug-in before anything is typed: the automated ones, those changed from their default
    /// (<paramref name="values"/>: the device's own, null while they are not read), and the one shown now.
    /// </summary>
    public static List<MenuControl> Short(IReadOnlyList<MenuControl> controls, IReadOnlyList<ParameterInfo>? values, string? now)
    {
        var changed = (values ?? []).Where(Changed).Select(x => x.Id.ToString()).ToHashSet(StringComparer.Ordinal);
        return [.. controls.Where(c => c.Automated || c.Id == now || c.Key is { } key && changed.Contains(key[(c.Device.Length + 1)..]))];
    }

    /// <summary>"Show automated parameters only": every control with a curve, of all devices, in the devices' order.</summary>
    public static List<MenuControl> Automated(AutomationFile file, LaneChain chain, string lane) =>
        [.. Devices(file, chain, lane).SelectMany(d => Controls(file, chain, lane, d.Id)).Where(c => c.Automated)];

    /// <summary>The control the menu goes to when a device is picked: the one it showed last, else its first automated one, else (when its controls are known) its first.</summary>
    public static MenuControl? First(IReadOnlyList<MenuControl> controls, string? last, bool known) =>
        controls.FirstOrDefault(c => c.Id == last) ?? controls.FirstOrDefault(c => c.Automated) ?? (known ? controls.FirstOrDefault() : null);

    // ---- Clearing (each one change of automation.json, so one undo) -------------------------------

    public static bool Clear(AutomationFile file, string lane, MenuControl control)
    {
        if (control.Key is { } key)
        {
            if (!file.HasDevice(lane, key)) return false;
            file.SetDevice(lane, key, new DeviceCurve([], 0, "", 0));
            return true;
        }
        if (control.Mixer is not { } parameter || !file.Has(lane, parameter)) return false;
        file.Set(lane, parameter, new AutomationCurve([], 0));
        return true;
    }

    /// <summary>All of a device's envelopes on the track; how many there were.</summary>
    public static int ClearDevice(AutomationFile file, string lane, string device)
    {
        if (device == Mixer)
        {
            var own = file.Lanes.GetValueOrDefault(lane)?.Keys.ToList() ?? [];
            foreach (var x in own) file.Set(lane, x, new AutomationCurve([], 0));
            return own.Count;
        }
        var keys = file.Devices.GetValueOrDefault(lane)?.Keys.Where(k => DeviceOf(k) == device).ToList() ?? [];
        foreach (string key in keys) file.SetDevice(lane, key, new DeviceCurve([], 0, "", 0));
        return keys.Count;
    }

    /// <summary>Every envelope of the track; how many there were.</summary>
    public static int ClearTrack(AutomationFile file, string lane) =>
        ClearDevice(file, lane, Mixer) + (file.Devices.GetValueOrDefault(lane)?.Keys.Select(DeviceOf).Distinct().ToList() ?? []).Sum(d => ClearDevice(file, lane, d));

    // ---- Values as text ---------------------------------------------------------------------------

    /// <summary>A built-in device's parameter behind a curve's key (null: a plug-in's).</summary>
    public static NativeParameter? NativeOf(LaneChain chain, string? key)
    {
        if (key is null || chain.Devices.FirstOrDefault(d => d.Id == DeviceOf(key)) is not { } d || !LaneChain.IsNative(d)) return null;
        return NativeDevices.Parameters(d.Path).FirstOrDefault(x => key == $"{d.Id}:{x.Id}");
    }

    private static string Number(double v, string format = "0.##") => (Math.Abs(v) < 0.005 ? 0 : v).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>A point's value with its unit: volume in %, pan as 50L to 50R, pitch in st, a built-in's own unit, a plug-in's in % of its range.</summary>
    public static string Text(AutomationParameter mixer, NativeParameter? native, bool device, double value)
    {
        if (device) return native?.Text(native.Value(value)) ?? $"{Number(value * 100, "0.#")} %";
        return mixer switch
        {
            AutomationParameter.Pan => Math.Round(value * 50, 1) switch { 0 => "C", < 0 and var l => $"{Number(-l, "0.#")}L", var r => $"{Number(r, "0.#")}R" },
            AutomationParameter.Pitch => $"{Number(value)} st",
            _ => $"{Number(value, "0.#")} %",
        };
    }

    /// <summary>What was typed for a point, as its value (with or without the unit), held in range; null when it is not a value.</summary>
    public static double? Parse(AutomationParameter mixer, NativeParameter? native, bool device, string? typed)
    {
        if (device && native is not null) return native.Parse(typed) is { } own ? native.Normalized(own) : null;
        string text = (typed ?? "").Trim().ToLowerInvariant().Replace(',', '.');
        if (text.Length == 0) return null;
        bool pan = !device && mixer == AutomationParameter.Pan;
        if (pan && text is "c" or "center" or "centre") return 0;
        int sign = 1;
        if (pan && text[^1] is 'l' or 'r') { if (text[^1] == 'l') sign = -1; text = text[..^1].TrimEnd(); }
        string number = new([.. text.TakeWhile(ch => char.IsAsciiDigit(ch) || ch is '.' or '-' or '+')]);
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v)) return null;
        // What follows the number must be the unit, not half of another number.
        string rest = text[number.Length..].Trim();
        string unit = pan ? "" : mixer == AutomationParameter.Pitch ? "st" : "%";
        if (rest.Length > 0 && rest != unit) return null;
        if (device) return Math.Clamp(v / 100, 0, 1);
        var (min, max, _, _) = AutomationFile.Range(mixer);
        return Math.Clamp(pan ? sign * v / 50 : v, min, max);
    }

    /// <summary>
    /// A curve's step (its values are rounded to it) as the box in the head shows it: in the unit of the values it rounds; 0 is
    /// "Smooth", not rounded.
    /// </summary>
    public static string StepText(AutomationParameter mixer, NativeParameter? native, bool device, double step)
    {
        if (step <= 1e-9) return "Smooth";
        if (device)
            return native is { Switch: true } ? "On/Off"
                : native is { Choices: not null } ? "By choice"
                // The higher a frequency, the more Hz a step is: it is so many octaves everywhere.
                : native is { Log: true, Units: "Hz" } ? $"{Number(step * Math.Log2(native.Max / native.Min))} oct"
                : native is null or { Log: true } ? $"{Number(step * 100, "0.#")} %"
                : Number(step * (native.Max - native.Min), step * (native.Max - native.Min) >= 10 ? "0" : "0.##") + (native.Units.Length > 0 ? " " + native.Units : "");
        return mixer switch
        {
            AutomationParameter.Pan => $"{Number(step * 50, "0.#")} L/R",
            AutomationParameter.Pitch => $"{Number(step)} st",
            _ => $"{Number(step, "0.#")} %",
        };
    }

    /// <summary>The step box's range and the least it changes by, in the curve's own values.</summary>
    public static (double Max, double By) StepRange(AutomationParameter mixer, NativeParameter? native, bool device) =>
        native is { Steps: > 0 } ? (1.0 / native.Steps, 1.0 / native.Steps) : device ? (0.5, 0.005) : mixer switch { AutomationParameter.Pan => (1, 0.02), AutomationParameter.Pitch => (12, 0.5), _ => (50, 1) };

    /// <summary>A name has a typed word in it; a typed number stands for that number only (1 is not in "Band 12").</summary>
    public static bool Matches(string name, string word)
    {
        bool number = word.All(char.IsAsciiDigit);
        for (int at = name.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0; at = at + 1 < name.Length ? name.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase) : -1)
            if (!number || !(at > 0 && char.IsAsciiDigit(name[at - 1])) && !(at + word.Length < name.Length && char.IsAsciiDigit(name[at + word.Length]))) return true;
        return false;
    }
}
