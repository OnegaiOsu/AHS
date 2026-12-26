using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace HSAssist.Desktop;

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

    /// <summary>HSASSIST_TRACE=file: shutdown steps are appended there (diagnostics).</summary>
    public static void Trace(string text)
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_TRACE") is { Length: > 0 } file)
            File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
    }

    /// <summary>Errors a UI action threw that were caught and written to crash.log (the app kept running).</summary>
    public static int Caught;

    /// <summary>%LocalAppData%\HSAssist\crash.log (or the test instance's settings folder).</summary>
    public static string CrashLog => Path.Combine(HSAssist.Server.AppSettings.Folder, "crash.log");

    /// <summary>Writes something into crash.log. Past <paramref name="most"/> bytes it starts again; the one before stays as crash.old.log.</summary>
    internal static void NoteCrash(string text, long most = 4 << 20)
    {
        try
        {
            Directory.CreateDirectory(HSAssist.Server.AppSettings.Folder);
            if (new FileInfo(CrashLog) is { Exists: true } log && log.Length > most) log.MoveTo(Path.ChangeExtension(CrashLog, ".old.log"), overwrite: true);
            File.AppendAllText(CrashLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool first = !File.Exists(HSAssist.Server.AppSettings.FilePath);
            var studio = new Studio();
            // A UI action that throws must not take the app (and the user's unsaved edits) down:
            // it is written to crash.log and shown in the status bar.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Caught++;
                NoteCrash($"{e.Exception}");
                studio.Say($"Something went wrong: {e.Exception.Message.TrimEnd('.')} (details in {CrashLog})", reveal: CrashLog);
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
        if (first) window.Opened += (_, _) => _ = FirstStart.Show(studio, window);
        // What a crash left on the disk.
        _ = Task.Run(HSAssist.Plugins.StateStore.Tidy);
        studio.Downloads.AtStart();
        _ = studio.Updates.AtStart();
    }
}
