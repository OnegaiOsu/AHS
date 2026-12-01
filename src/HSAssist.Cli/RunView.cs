using System.Diagnostics;
using System.Globalization;
using Spectre.Console;

namespace HSAssist.Cli;

/// <summary>Receives progress for named stages: fraction 0..1 and an optional detail line.</summary>
public delegate void StageReporter(string stage, double fraction, string? detail = null);

/// <summary>
/// Shows a run's stages. In a terminal it draws live progress bars with elapsed times and a
/// GPU memory gauge; when output is redirected (logs, CI) it prints one plain line per stage.
/// </summary>
public static class RunView
{
    public static T Track<T>(string title, IReadOnlyList<string> stages, Func<StageReporter, T> work)
    {
        return Console.IsOutputRedirected ? TrackPlain(title, work) : TrackLive(title, stages, work);
    }

    private static T TrackLive<T>(string title, IReadOnlyList<string> stages, Func<StageReporter, T> work)
    {
        AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(title)}[/]").LeftJustified());
        T result = default!;
        AnsiConsole.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(new TaskDescriptionColumn { Alignment = Justify.Left }, new ProgressBarColumn(),
                     new PercentageColumn(), new ElapsedTimeColumn(), new SpinnerColumn())
            .Start(context =>
            {
                var tasks = stages.ToDictionary(s => s, s => context.AddTask(Describe(s, null), autoStart: false, maxValue: 100));
                var gpu = Gpu.Query() is null ? null : context.AddTask("GPU", autoStart: true, maxValue: 100);
                using var gpuTimer = gpu is null ? null : new Timer(_ => UpdateGpu(gpu), null, 0, 1000);

                result = work((stage, fraction, detail) =>
                {
                    if (!tasks.TryGetValue(stage, out var task)) return;
                    if (!task.IsStarted) task.StartTask();
                    task.Value = Math.Clamp(fraction, 0, 1) * 100;
                    task.Description = Describe(stage, detail);
                    if (fraction >= 1) task.StopTask();
                });
                if (gpu is not null) { UpdateGpu(gpu); gpu.StopTask(); }
            });
        return result;
    }

    private static T TrackPlain<T>(string title, Func<StageReporter, T> work)
    {
        Console.WriteLine();
        Console.WriteLine($"== {title}");
        var timers = new Dictionary<string, Stopwatch>();
        var finished = new Dictionary<string, (double Seconds, string? Detail)>();

        // A stage's line is printed once another stage reports (or at the end), so a detail
        // added after a stage finished (such as an outcome note) still makes it onto the line.
        void Flush(string? except)
        {
            foreach (var (stage, (seconds, detail)) in finished.Where(f => f.Key != except).ToList())
            {
                Console.WriteLine($"  {stage}: {seconds:F1} s{(detail is null ? "" : $" ({detail})")}");
                finished.Remove(stage);
            }
        }

        var result = work((stage, fraction, detail) =>
        {
            Flush(except: stage);
            if (!timers.TryGetValue(stage, out var timer))
                timers[stage] = timer = Stopwatch.StartNew();
            if (fraction >= 1)
                finished[stage] = (finished.TryGetValue(stage, out var f) ? f.Seconds : timer.Elapsed.TotalSeconds, detail ?? f.Detail);
        });
        Flush(except: null);
        return result;
    }

    private static string Describe(string stage, string? detail) =>
        detail is null ? $"{Markup.Escape(stage),-26}" : $"{Markup.Escape(stage),-26}[grey]{Markup.Escape(detail)}[/]";

    private static void UpdateGpu(ProgressTask task)
    {
        var gpu = Gpu.Query();
        if (gpu is null) return;
        task.Value = 100.0 * gpu.UsedMiB / gpu.TotalMiB;
        task.Description = $"{"GPU",-26}[grey]{Markup.Escape(gpu.Name)}, {gpu.UsedMiB / 1024.0:F1} of {gpu.TotalMiB / 1024.0:F1} GB, {gpu.UtilizationPercent}% busy[/]";
    }
}

/// <summary>Live GPU name, memory and load, read from nvidia-smi (null when it is not available).</summary>
public sealed record Gpu(string Name, int UsedMiB, int TotalMiB, int UtilizationPercent)
{
    public static Gpu? Query()
    {
        try
        {
            var info = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null) return null;
            string line = process.StandardOutput.ReadLine() ?? "";
            process.WaitForExit(2000);
            var f = line.Split(',', StringSplitOptions.TrimEntries);
            return f.Length < 4 ? null : new Gpu(f[0],
                int.Parse(f[1], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture),
                int.Parse(f[3], CultureInfo.InvariantCulture));
        }
        catch (Exception)
        {
            return null;   // no NVIDIA driver tools: simply no gauge
        }
    }
}
