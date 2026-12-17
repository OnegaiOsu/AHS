using System.Diagnostics;
using HSAssist.Core.Platform;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// <c>HSAssist.exe --selftest-import &lt;song&gt; &lt;log&gt;</c>: no window. Imports the song as a new project the way the
/// app does and writes where the files were found, which device the models ran on (and why not the GPU), and the
/// stage timings. For checking an install on a machine, with or without the GPU pack.
/// </summary>
internal static class SelfTest
{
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

    private static string? ModuleOf(string name) =>
        Process.GetCurrentProcess().Modules.Cast<ProcessModule>().FirstOrDefault(m => m.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase))?.FileName;
}
