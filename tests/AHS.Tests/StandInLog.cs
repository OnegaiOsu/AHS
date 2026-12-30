namespace AHS.Tests;

/// <summary>What the stand-in for the plug-in host wrote down.</summary>
internal static class StandInLog
{
    /// <summary>The lines so far (none: it wrote nothing yet). It may go on writing meanwhile.</summary>
    public static List<string> Read(string folder)
    {
        string log = Path.Combine(folder, "standin.log");
        if (!File.Exists(log)) return [];
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return [.. reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)];
    }
}
