using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HSAssist.Desktop.Tests;

/// <summary>
/// The app's UI thread for the tests. Avalonia is set up once in a process and belongs to one thread, so every test runs on
/// that one, from its first line to its last. Nothing opens on the screen.
/// </summary>
internal static class Ui
{
    /// <summary>Everything the app writes meanwhile (settings, projects) is in here; it goes when the tests are over.</summary>
    public static string Root { get; } = Path.Combine(Path.GetTempPath(), $"ahs-ui-{Guid.NewGuid():N}");

    private static readonly BlockingCollection<Action> Work = [];

    static Ui()
    {
        Directory.CreateDirectory(Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
        // Never the user's own settings, projects or graphics card.
        Environment.SetEnvironmentVariable("HSASSIST_SETTINGS_DIR", Path.Combine(Root, "settings"));
        Environment.SetEnvironmentVariable("HSASSIST_PROJECTS_DIR", Path.Combine(Root, "projects"));
        Environment.SetEnvironmentVariable("HSASSIST_CPU", "1");
        var thread = new Thread(() =>
        {
            AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
            foreach (var work in Work.GetConsumingEnumerable()) work();
        }) { IsBackground = true, Name = "UI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static void Run(Action test)
    {
        var done = new TaskCompletionSource();
        Work.Add(() => { try { test(); done.SetResult(); } catch (Exception e) { done.SetException(e); } });
        done.Task.GetAwaiter().GetResult();
    }

    /// <summary>Everything that waits on the UI thread is done, and drawn; with a time, whatever comes up within it too.</summary>
    public static void Pump(int ms = 0)
    {
        long until = Environment.TickCount64 + ms;
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            if (ms > 0) Thread.Sleep(5);
        } while (Environment.TickCount64 < until);
    }

    /// <summary>Waits until something is so, for work that is done on another thread; says what never came.</summary>
    public static void Until(Func<bool> so, string what, int seconds = 10)
    {
        long until = Environment.TickCount64 + seconds * 1000;
        while (!so())
        {
            Assert.True(Environment.TickCount64 < until, $"Waited {seconds} s for {what}.");
            Pump(20);
        }
    }
}
