using AHS.Server;

namespace AHS.Desktop.Timeline;

/// <summary>What automation was copied: points selected on a curve, one curve, or every curve of a track.</summary>
internal enum CopyOf { Points, Curve, Track }

/// <summary>
/// The automation copied last, also from another project, and whether it is what was copied last of all: then Ctrl+V takes it.
/// Hits and MIDI clips copied after it go first again (they are kept where they are copied): the clips of a time range before those
/// that were copied by themselves, if the range was copied later.
/// </summary>
internal static class CopiedLast
{
    /// <param name="Name">What it is, for the menus and messages: "Kick Volume", or a track's name.</param>
    public sealed record Automation(CopyOf What, AutomationCopy Copy, string Name);

    public static Automation? Curves { get; private set; }
    public static bool IsAutomation { get; private set; }

    public static void Put(CopyOf what, AutomationCopy copy, string name) => (Curves, IsAutomation) = (new(what, copy, name), true);
    /// <summary>A time range over a MIDI track was copied last: Ctrl+V takes that, also on a MIDI track.</summary>
    public static bool IsSection { get; private set; }

    /// <summary>Hits or MIDI clips were copied.</summary>
    /// <param name="section">A time range over a MIDI track, also one that has no clips there.</param>
    public static void PutOther(bool section = false) => (IsAutomation, IsSection) = (false, section);
}
