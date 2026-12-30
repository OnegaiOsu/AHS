using System.Globalization;

namespace HSAssist.Core.Effects;

/// <summary>
/// A built-in device's control: its id (as a plug-in parameter's, so curves are "deviceId:id") and what a curve's 0..1 stands
/// for. That is a range (<see cref="Log"/>: each octave as wide as the next, for frequencies and times), a switch (on from 0.5)
/// or a list of <see cref="Choices"/>.
/// </summary>
public sealed record NativeParameter(uint Id, string Title, double Min, double Max, string Units, bool Switch = false)
{
    /// <summary>Its name in the device's saved settings.</summary>
    public string Key { get; init; } = "";
    public double Default { get; init; }
    public bool Log { get; init; }
    /// <summary>The names of the values 0, 1, 2 ... it has.</summary>
    public IReadOnlyList<string>? Choices { get; init; }
    /// <summary>The end of its range where it does nothing: shown as "Off".</summary>
    public double? Off { get; init; }

    /// <summary>A control of several choices. Its default is the first.</summary>
    public static NativeParameter Of(uint id, string title, string key, params string[] choices) => new(id, title, 0, choices.Length - 1, "") { Key = key, Choices = choices };

    /// <summary>How many steps it has (0: it slides).</summary>
    public int Steps => Switch ? 1 : Choices is { } all ? all.Count - 1 : 0;

    public double Value(double normalized)
    {
        double at = Math.Clamp(normalized, 0, 1);
        if (Steps > 0) return Min + Math.Floor(at * Steps + 0.5) * (Max - Min) / Steps;
        // The ends exactly: some of them are "Off".
        return at <= 0 ? Min : at >= 1 ? Max : Log ? Min * Math.Pow(Max / Min, at) : Min + at * (Max - Min);
    }

    public double Normalized(double value) =>
        Switch ? (value >= 0.5 ? 1 : 0)
        : Math.Clamp(Log ? Math.Log(Math.Clamp(value, Min, Max) / Min) / Math.Log(Max / Min) : (value - Min) / (Max - Min), 0, 1);

    /// <summary>A value held in its range (one of its choices, for a list); not a number is its default.</summary>
    public double Held(double value) => !double.IsFinite(value) ? Default : Steps > 0 ? Math.Round(Math.Clamp(value, Min, Max)) : Math.Clamp(value, Min, Max);

    // ---- As text --------------------------------------------------------------------------------------

    private static string Number(double v, string format = "0.##") => (Math.Abs(v) < 0.005 ? 0 : v).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Three figures: 85, 850, 1.25.</summary>
    private static string Figures(double v) => Number(v, v >= 100 ? "0" : v >= 10 ? "0.#" : "0.##");

    /// <summary>A value as it is shown: "On", "Low pass", "-3.5 dB", "1.25 kHz".</summary>
    public string Text(double value)
    {
        if (Switch) return value >= 0.5 ? "On" : "Off";
        if (Choices is { } all) return all[(int)Held(value)];
        if (value == Off) return "Off";
        return Units switch
        {
            "Hz" => Math.Round(value) >= 1000 ? $"{Figures(value / 1000)} kHz" : $"{Figures(value)} Hz",
            "ms" when Log => Math.Round(value) >= 1000 ? $"{Figures(value / 1000)} s" : $"{Figures(value)} ms",
            "" => Number(value),
            _ => $"{Number(value)} {Units}",
        };
    }

    /// <summary>The same for a small box beside its name and unit: "-3.5", "1.25k".</summary>
    public string Short(double value)
    {
        if (Steps > 0 || value == Off) return Text(value);
        if (Units == "Hz") return Math.Round(value) >= 1000 ? $"{Figures(value / 1000)}k" : Figures(value);
        return Units is "dB" ? Number(value, "0.0") : Log ? Figures(value) : Number(value, Math.Abs(value) >= 100 ? "0" : "0.#");
    }

    /// <summary>What was typed, as a value in its range: with or without the unit, "2.5k" for 2500 Hz, a choice by its name or how that begins. Null: it is none.</summary>
    public double? Parse(string? typed)
    {
        string text = (typed ?? "").Trim().ToLowerInvariant().Replace(',', '.');
        if (text.Length == 0) return null;
        if (Switch) return text switch { "on" or "1" => 1, "off" or "0" => 0, _ => null };
        if (Choices is { } all)
        {
            for (int i = 0; i < all.Count; i++) if (all[i].Equals(text, StringComparison.OrdinalIgnoreCase)) return i;
            for (int i = 0; i < all.Count; i++) if (all[i].StartsWith(text, StringComparison.OrdinalIgnoreCase)) return i;
            return null;
        }
        if (Off is { } off && text == "off") return off;
        string number = new([.. text.TakeWhile(ch => char.IsAsciiDigit(ch) || ch is '.' or '-' or '+')]);
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v)) return null;
        // What follows the number must be a unit of it, not half of another number.
        string unit = text[number.Length..].Trim();
        double? times = unit.Length == 0 || unit == Units.ToLowerInvariant() ? 1 : (Units, unit) switch
        {
            ("Hz", "k" or "khz") => 1000,
            ("ms", "s") => 1000,
            ("s", "ms") => 0.001,
            _ => null,
        };
        return times is { } by ? Math.Clamp(v * by, Min, Max) : null;
    }
}
