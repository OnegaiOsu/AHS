using System.Runtime.CompilerServices;

namespace HSAssist.Tests;

/// <summary>The tests have settings and caches of their own, never those of the AHS on this computer. The folder goes when they are over.</summary>
internal static class OwnSettings
{
    [ModuleInitializer]
    internal static void Use()
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_SETTINGS_DIR") is { Length: > 0 }) return;
        string folder = Path.Combine(Path.GetTempPath(), $"hsassist-tests-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("HSASSIST_SETTINGS_DIR", folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
    }
}
