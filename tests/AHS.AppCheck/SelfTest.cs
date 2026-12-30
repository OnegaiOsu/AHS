using System.Diagnostics;
using HSAssist.Core.Packs;
using HSAssist.Core.Platform;
using HSAssist.Core.Updates;
using HSAssist.Server;

namespace HSAssist.Desktop.AppCheck;

/// <summary>Checks of an install on a machine, without a window. This program lies in the folder of that install then.</summary>
internal static class SelfTest
{
    /// <summary>
    /// <c>--selftest-import &lt;song&gt; &lt;log&gt;</c>: imports the song as a new project the way the app does and writes where the files
    /// were found, which device the models ran on (and why not the GPU), and the stage timings.
    /// </summary>
    public static int Import(string song, string log)
    {
        var lines = new List<string>();
        void Line(string text) { lines.Add(text); File.WriteAllLines(log, lines); }
        var clock = Stopwatch.StartNew();
        var paths = AppPaths.Resolve();
        Line($"install {paths.InstallDir}; data {paths.DataDir}; cache {paths.CacheDir}; projects {paths.ProjectsDir}; development={paths.IsDevelopment}");
        Line($"models searched: {string.Join(" | ", paths.ModelDirs)}; gpu searched: {string.Join(" | ", paths.GpuDirs)}");
        var state = new AppState(paths, []);
        Line($"state ready in {clock.Elapsed.TotalSeconds:0.0} s; device asked: {state.Sessions.Device}");
        var job = state.NewProject(song);
        while (!job.Finished) Thread.Sleep(200);
        Line($"import finished in {clock.Elapsed.TotalSeconds:0.0} s; error: {job.Error ?? "none"}");
        Line($"stages: {string.Join(", ", job.Stages.Select(s => $"{s.Name} {s.Seconds:0.0} s"))}");
        Line($"device after: {state.Sessions.Device}; fallback reason: {state.Sessions.FallbackReason ?? "none"}; ran on CPU: {job.RanOnCpu}; kit stems: {state.Session?.Kit.Names.Count}");
        Line($"onnxruntime loaded from: {ModuleOf("onnxruntime.dll")}; cuda provider: {ModuleOf("onnxruntime_providers_cuda.dll") ?? "not loaded"}");
        Line($"process: {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private, {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB peak working set");
        return job.Error is null ? 0 : 1;
    }

    /// <summary>
    /// <c>--selftest-update &lt;log&gt; [install]</c>: looks for a newer release and writes what it found; with <c>install</c> also
    /// downloads it, starts the installer and ends.
    /// </summary>
    public static int Update(string log, bool install)
    {
        void Line(string text) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        try
        {
            Line($"AHS {Updater.Current} (process {Environment.ProcessId}) in {AppContext.BaseDirectory}; releases from {Updater.TestFeed ?? UpdateFeed.GitHubReleases}, models {Updater.Models() ?? "none"}");
            var found = Updater.Feed().NewerAsync(Updater.Current, Updater.Models()).GetAwaiter().GetResult();
            Line(found is null ? "no newer release" : $"newer: {found.Version} \"{found.Title}\", {found.FileName}, {found.Size} bytes, sha256 {found.Sha256}");
            if (found is null || !install) return 0;
            found = Updater.SignedAsync(found, Updater.Feed(), UpdateKeys.Accepted).GetAwaiter().GetResult();
            Line($"keys: {UpdateKeys.Accepted.Count}; signature: {found.Signature?.Trim() ?? "not asked for"}");
            UpdateFolder.Clean(Updater.Folder, Updater.Current, keep: found.Version);
            new PackDownloader().InstallAsync(found.AsPack(), Updater.Folder).GetAwaiter().GetResult();
            Line($"downloaded and checked: {found.PathIn(Updater.Folder)}");
            Updater.Launch(found, UpdateKeys.Accepted, Updater.Start);
            Line("installer started; closing");
            return 0;
        }
        catch (Exception e) { Line($"failed: {e}"); return 1; }
    }

    private static string? ModuleOf(string name) =>
        Process.GetCurrentProcess().Modules.Cast<ProcessModule>().FirstOrDefault(m => m.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase))?.FileName;
}
