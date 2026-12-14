using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace HSAssist.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class App : Avalonia.Application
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

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var studio = new Studio();
            var window = new MainWindow(studio);
            desktop.MainWindow = window;
            desktop.Exit += (_, _) =>
            {
                Trace("exit: disposing");
                studio.Dispose();     // stops the plug-in host (its pipe threads would keep the process alive)
                Trace("exit: disposed");
            };
            // --smoke <project folder> <log file>: opens the project, waits for live playback to be
            // ready, writes what it saw and closes (a check that needs no one at the screen).
            if (desktop.Args is ["--smoke", var folder, var log]) Smoke.Run(studio, window, folder, log);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
