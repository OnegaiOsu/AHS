using HSAssist.Server;

namespace HSAssist.Desktop.Timeline;

/// <summary>What automation was copied: points selected on a curve, one curve, or every curve of a track.</summary>
internal enum CopyOf { Points, Curve, Track }

/// <summary>
/// The automation copied last, also from another project, and whether it is what was copied last of all: then Ctrl+V takes it.
/// Hits and MIDI clips copied after it go first again (they are kept where they are copied).
/// </summary>
internal static class CopiedLast
{
    /// <param name="Name">What it is, for the menus and messages: "Kick Volume", or a track's name.</param>
    public sealed record Automation(CopyOf What, AutomationCopy Copy, string Name);

    public static Automation? Curves { get; private set; }
    public static bool IsAutomation { get; private set; }

    public static void Put(CopyOf what, AutomationCopy copy, string name) => (Curves, IsAutomation) = (new(what, copy, name), true);
    /// <summary>Hits or a MIDI clip were copied.</summary>
    public static void PutOther() => IsAutomation = false;
}
