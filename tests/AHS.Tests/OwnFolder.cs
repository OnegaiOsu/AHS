using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HSAssist.Tests;

/// <summary>
/// What a run of the tests writes is in one folder of its own, the app's settings and caches too: never those of the AHS on this
/// computer. The folder goes when the run is over, and what a run that was ended early left goes with the next one.
/// </summary>
internal static class OwnFolder
{
    private const string Name = "ahs-tests-";

    [ModuleInitializer]
    internal static void Use()
    {
        string temp = Path.GetTempPath();
        // A process that tests start has theirs already.
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(temp)).StartsWith(Name, StringComparison.Ordinal)) return;
        foreach (string left in Directory.GetDirectories(temp, Name + "*"))
            if (!Runs(Path.GetFileName(left)[Name.Length..].Split('-')[0])) Clear(left);
        string mine = Path.Combine(temp, $"{Name}{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(mine);
        foreach (string name in new[] { "TMP", "TEMP" }) Environment.SetEnvironmentVariable(name, mine);
        Environment.SetEnvironmentVariable("HSASSIST_SETTINGS_DIR", Path.Combine(mine, "settings"));
        // The stand-ins for plug-ins are files the tests make, which no scan has found; one that is to be a stranger has a name or a folder that begins with "unlisted".
        string all = Path.GetTempPath();
        HSAssist.Plugins.PluginList.Installed.Also = path => path.StartsWith(all, StringComparison.OrdinalIgnoreCase)
            && !path[all.Length..].Split('/', '\\').Any(part => part.StartsWith("unlisted", StringComparison.OrdinalIgnoreCase));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Clear(mine);
    }

    private static bool Runs(string id)
    {
        if (!int.TryParse(id, out int process)) return false;
        try { using var p = Process.GetProcessById(process); return !p.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    /// <summary>File by file: one that is still open does not keep the rest.</summary>
    private static void Clear(string folder)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* with the next run */ }
    }
}
