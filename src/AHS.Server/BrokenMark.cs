using AHS.Core.IO;
using AHS.Osu;

namespace AHS.Server;

/// <summary>
/// What the export says about broken sound (<see cref="AHS.Core.Effects.BrokenSound"/>) that was silenced in a rendered sound. It is
/// kept in a mark beside the sound, so that it is said again when the sound is not rendered anew, and goes when it comes out whole.
/// </summary>
internal static class BrokenMark
{
    public const string Ending = ".broken";
    private const string Device = "plugin-broken", Sample = "sample-broken";

    public static ApplyWarning Of(string track, string device) => new(Device, $"{track}: {device} gave broken sound. It is silent there.");
    public static ApplyWarning OfSample(string track) => new(Sample, $"{track}: its sound is broken before the first device. It is silent there.");

    /// <summary>Marks a sound that was just rendered with what was said of it meanwhile.</summary>
    /// <param name="track">Whom the notes name first: it may have another name when they are said again (empty: it stays as it is).</param>
    public static void Set(string sound, IEnumerable<ApplyWarning> said, string track = "")
    {
        string mark = sound + Ending, start = Start(track);
        string[] lines = [.. said.Where(n => n.Code is Device or Sample).Distinct().Select(n => $"{n.Code} {(n.Text.StartsWith(start, StringComparison.Ordinal) ? n.Text[start.Length..] : n.Text)}")];
        if (lines.Length > 0) AtomicFile.WriteAllText(mark, string.Join('\n', lines));
        else if (File.Exists(mark)) File.Delete(mark);
    }

    /// <summary>Says again what a sound is marked with, once.</summary>
    public static void Tell(string sound, List<ApplyWarning>? notes, Func<string>? track = null)
    {
        if (notes is null || !File.Exists(sound + Ending)) return;
        string start = Start(track?.Invoke() ?? "");
        foreach (string line in AtomicFile.ReadAllText(sound + Ending).Split('\n'))
            if (line.Split(' ', 2) is [Device or Sample, var text] && new ApplyWarning(line[..line.IndexOf(' ')], start + text) is var note && !notes.Contains(note)) notes.Add(note);
    }

    private static string Start(string track) => track.Length > 0 ? track + ": " : "";
}
