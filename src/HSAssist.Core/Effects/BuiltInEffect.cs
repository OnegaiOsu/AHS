using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSAssist.Core.Effects;

/// <summary>
/// The built-in effects that playback and the export run through the same code (<see cref="StreamEffect"/>): what names each one,
/// its controls and their settings. The settings are kept as JSON, one value for each control by its key.
/// </summary>
public sealed class BuiltInEffect
{
    /// <summary>The device path that names it ("native:eq").</summary>
    public string Path { get; }
    public string Name { get; }
    /// <summary>A few words for the browser.</summary>
    public string About { get; }
    /// <summary>Its controls; each one's id is its place here.</summary>
    public IReadOnlyList<NativeParameter> Parameters { get; }
    /// <summary>One sound in both channels can come out as two.</summary>
    public bool Widens { get; }
    /// <summary>By its settings: how long it rings on after a sound until that is so many dB down, seconds.</summary>
    private readonly Func<double[], double, double>? _rings;

    private readonly Func<BuiltInEffect, int, double[], StreamEffect> _make;

    private BuiltInEffect(string path, string name, string about, IReadOnlyList<NativeParameter> parameters, Func<BuiltInEffect, int, double[], StreamEffect> make,
                          bool widens = false, Func<double[], double, double>? rings = null) =>
        (Path, Name, About, Parameters, _make, Widens, _rings) = (path, name, about, parameters, make, widens, rings);

    /// <summary>All of them, in the order the browser lists them.</summary>
    public static IReadOnlyList<BuiltInEffect> All { get; } =
    [
        new("native:eq", "EQ", "low cut, low, mid, high", Equalizer.Controls, (kind, rate, x) => new Equalizer(kind, rate, x)),
        new("native:transient", "Transient shaper", "attack, sustain", TransientShaper.Controls, (kind, rate, x) => new TransientShaper(kind, rate, x)),
        new("native:saturator", "Saturator", "drive, soft or hard", Saturator.Controls, (kind, rate, x) => new Saturator(kind, rate, x)),
        new("native:filter", "Filter", "low, band or high pass", PassFilter.Controls, (kind, rate, x) => new PassFilter(kind, rate, x)),
        new("native:bitcrusher", "Bitcrusher", "bits, sample rate", Bitcrusher.Controls, (kind, rate, x) => new Bitcrusher(kind, rate, x)),
        new("native:reverb", "Short reverb", "size, decay, damping", Reverb.Controls, (kind, rate, x) => new Reverb(kind, rate, x), widens: true, Reverb.Rings),
    ];

    public static BuiltInEffect? Of(string path) => All.FirstOrDefault(x => x.Path == path);

    public StreamEffect Create(string state, int rate) => _make(this, rate, Settings(state));

    /// <summary>About how long it rings on after a sound until that is <paramref name="db"/> down, seconds. A control that is <paramref name="automated"/> may be at its highest.</summary>
    public double Rings(string state, double db, IEnumerable<uint> automated)
    {
        if (_rings is null) return 0;
        double[] values = Settings(state);
        foreach (uint id in automated) if (id < values.Length) values[id] = Parameters[(int)id].Max;
        return _rings(values, db);
    }

    // ---- Settings -------------------------------------------------------------------------------------

    /// <summary>The values in a device's saved settings, by id. What is missing or makes no sense is the control's default.</summary>
    public double[] Settings(string state)
    {
        JsonObject? saved = null;
        if (!string.IsNullOrWhiteSpace(state))
            try { saved = JsonNode.Parse(state) as JsonObject; }
            catch (JsonException) { /* the defaults */ }
        return [.. Parameters.Select(x => ValueIn(saved, x))];
    }

    private static double ValueIn(JsonObject? saved, NativeParameter x)
    {
        if (saved?[x.Key] is not JsonValue value) return x.Default;
        if (value.TryGetValue(out double number)) return x.Held(number);
        return value.TryGetValue(out string? name) && x.Choices?.ToList().FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at ? at : x.Default;
    }

    /// <summary>Values as the settings are saved: the same values make the same text.</summary>
    public string State(IReadOnlyList<double> values)
    {
        var saved = new JsonObject();
        foreach (var x in Parameters)
            saved[x.Key] = x.Choices is { } all ? all[(int)x.Held(values[(int)x.Id])] : Tidy(x, x.Held(values[(int)x.Id]));
        return saved.ToJsonString();
    }

    public string DefaultState => State([.. Parameters.Select(x => x.Default)]);

    /// <summary>Without the digits that turning a value into a place on a scale and back leaves behind.</summary>
    private static double Tidy(NativeParameter x, double value) =>
        x.Log ? Math.Round(value, Math.Clamp(4 - (int)Math.Floor(Math.Log10(value)), 0, 8)) : Math.Round(value, 4);
}
