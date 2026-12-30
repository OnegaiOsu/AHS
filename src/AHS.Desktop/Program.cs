using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace AHS.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args) => AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public class App : Avalonia.Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Look.Apply(this);
    }

    /// <summary>AHS_TRACE=file: shutdown steps are appended there (diagnostics).</summary>
    public static void Trace(string text)
    {
        if (Environment.GetEnvironmentVariable("AHS_TRACE") is { Length: > 0 } file)
            File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
    }

    /// <summary>Errors a UI action threw that were caught and written to crash.log (the app kept running).</summary>
    public static int Caught;

    /// <summary>An error nothing in the app expected: written to crash.log and shown in the status bar.</summary>
    internal static void Fault(Studio studio, Exception e)
    {
        Interlocked.Increment(ref Caught);
        NoteCrash($"{e}");
        studio.Say($"Something went wrong: {e.Message.TrimEnd('.')} (details in {CrashLog})", reveal: CrashLog);
    }

    /// <summary>%LocalAppData%\AHS\crash.log (or the test instance's settings folder).</summary>
    public static string CrashLog => Path.Combine(AHS.Server.AppSettings.Folder, "crash.log");

    /// <summary>Writes something into crash.log. Past <paramref name="most"/> bytes it starts again; the one before stays as crash.old.log.</summary>
    internal static void NoteCrash(string text, long most = 4 << 20)
    {
        try
        {
            Directory.CreateDirectory(AHS.Server.AppSettings.Folder);
            if (new FileInfo(CrashLog) is { Exists: true } log && log.Length > most) log.MoveTo(Path.ChangeExtension(CrashLog, ".old.log"), overwrite: true);
            File.AppendAllText(CrashLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>What was not saved as AHS closed. The windows are gone by then: the next start says it.</summary>
    private static string LostFile => Path.Combine(AHS.Server.AppSettings.Folder, "not-saved.txt");

    internal static void NoteLost(string text)
    {
        NoteCrash(text);
        try { File.AppendAllText(LostFile, text + Environment.NewLine); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Says once what the last run could not save.</summary>
    internal static void SayLost(Studio studio)
    {
        try
        {
            if (!File.Exists(LostFile)) return;
            string text = string.Join(' ', File.ReadAllLines(LostFile));
            File.Delete(LostFile);
            studio.Say(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next start */ }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool first = !File.Exists(AHS.Server.AppSettings.FilePath);
            var studio = new Studio();
            // A UI action that throws must not take the app (and the user's unsaved edits) down:
            // it is written to crash.log and shown in the status bar.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Fault(studio, e.Exception);
                e.Handled = true;
            };
            var window = new MainWindow(studio);
            studio.WatchForFreezes();
            desktop.MainWindow = window;
            desktop.Exit += (_, _) =>
            {
                Trace("exit: disposing");
                studio.Dispose();     // stops the plug-in host (its pipe threads would keep the process alive)
                Trace("exit: disposed");
            };
            Begin(studio, window, first);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The window is about to open: what the app does by itself then.</summary>
    /// <param name="first">AHS was not started on this computer before.</param>
    protected virtual void Begin(Studio studio, MainWindow window, bool first)
    {
        if (first) window.Opened += (_, _) => studio.Start(() => FirstStart.Show(studio, window));
        SayLost(studio);
        // What a crash left on the disk.
        studio.Background(AHS.Plugins.StateStore.Tidy);
        studio.Background(() => AHS.Server.ProjectFileEndpoints.Tidy(studio.State.ProjectsRoot));
        if (!studio.State.Paths.IsDevelopment) studio.Background(OldShortcuts.Lead);
        studio.Downloads.AtStart();
        studio.Start(studio.Updates.AtStart);
    }
}
