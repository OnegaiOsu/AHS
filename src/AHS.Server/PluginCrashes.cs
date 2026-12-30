using System.Globalization;
using HSAssist.Core.IO;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// What is kept of plug-in hosts that went down: a text file about each of the last ones, in the app's settings folder. The records
/// the hosts keep while they run are there too (<see cref="HostRecord"/>).
/// </summary>
public static class PluginCrashes
{
    public static string Folder => Path.Combine(AppSettings.Folder, "plugin-crashes");
    private const int Kept = 20;

    /// <summary>Writes the report about one; returns its file, or null when it cannot be written.</summary>
    /// <param name="version">The app's.</param>
    /// <param name="nameOf">What a track is called.</param>
    public static string? Write(HostCrash crash, string version, Func<string, string> nameOf)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string file = Path.Combine(Folder, crash.At.ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) + ".txt");
            AtomicFile.WriteAllText(file, crash.Report(version, nameOf));
            foreach (string old in Directory.EnumerateFiles(Folder, "????-??-?? ??.??.??.txt").Order(StringComparer.Ordinal).SkipLast(Kept).ToList()) File.Delete(old);
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
