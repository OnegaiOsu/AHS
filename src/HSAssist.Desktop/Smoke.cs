using System.Diagnostics;
using Avalonia.Threading;

namespace HSAssist.Desktop;

/// <summary>An unattended check of a build: open a project, get live playback ready, report, close.</summary>
public static class Smoke
{
    public static void Run(Studio studio, MainWindow window, string folder, string log)
    {
        var lines = new List<string>();
        var clock = Stopwatch.StartNew();
        void Line(string text) => lines.Add($"{clock.Elapsed.TotalSeconds,6:0.0} s  {text}");
        window.Opened += (_, _) =>
        {
            Line($"window open, {studio.State.SavedProjects().Count} saved project(s) listed");
            studio.Opened += job =>
            {
                Line(job.Error is null ? $"project open ({job.Seconds:0.0} s): {string.Join(", ", job.Stages.Select(s => $"{s.Name} {s.Seconds:0.0} s"))}" : $"open failed: {job.Error}");
                if (studio.Project is { } p)
                    Line($"{p.Lanes.Count} lanes, {p.Hits.Count} hits, placedOnly={p.Refine.PlacedOnly}, {p.Mix.DurationSeconds:0.0} s song");
                var started = clock.Elapsed;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                timer.Tick += (_, _) =>
                {
                    var s = studio.Status;
                    bool ready = s is { Output.Rate: > 0 } || clock.Elapsed - started > TimeSpan.FromSeconds(60);
                    if (!ready) return;
                    timer.Stop();
                    Line(s is null ? "no engine status" : $"engine: output '{s.Output.Name}' {s.Output.Rate} Hz, plug-in latency {s.PluginLatencyMs:0.0} ms, error={s.Error ?? "none"}");
                    Line($"process: {Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB private, {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB working set");
                    File.WriteAllLines(log, lines);
                    App.Trace("smoke: closing the window");
                    window.Close();
                    App.Trace("smoke: window closed");
                };
                timer.Start();
            };
            studio.OpenProject(folder);
        };
    }
}
