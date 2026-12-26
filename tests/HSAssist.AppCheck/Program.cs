using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace HSAssist.Desktop.AppCheck;

/// <summary>
/// The checks of the real app that need no one at the screen:
/// <code>
/// HSAssist.AppCheck.exe --smoke "&lt;project folder&gt;" &lt;log&gt;       opens the project (a copy) in the app's window, goes through what can be done in it, and closes
/// HSAssist.AppCheck.exe --selftest-import &lt;song&gt; &lt;log&gt;
/// HSAssist.AppCheck.exe --selftest-update &lt;log&gt; [install]
/// </code>
/// The exit code is 0 only when all went well: 1 when a line of the log says FAIL, 2 when it was started another way.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        switch (args)
        {
            case ["--smoke", _, _]:
                // Lists and menus stay inside the window (off to the side): as windows of their own they would open on the user's screen.
                int ended = AppBuilder.Configure<CheckedApp>().UsePlatformDetect().With(new Win32PlatformOptions { OverlayPopups = true }).StartWithClassicDesktopLifetime(args);
                return ended != 0 ? ended : Smoke.Done && Smoke.Failures == 0 ? 0 : 1;
            case ["--selftest-import", var song, var log]: return SelfTest.Import(song, log);
            case ["--selftest-update", var log]: return SelfTest.Update(log, install: false);
            case ["--selftest-update", var log, "install"]: return SelfTest.Update(log, install: true);
            default: return 2;
        }
    }
}

/// <summary>The app with the check in charge of its window.</summary>
internal sealed class CheckedApp : App
{
    protected override void Begin(Studio studio, MainWindow window, bool first)
    {
        // Off to the side and not activated: the check must not take clicks meant for the user's own window.
        window.ShowActivated = false;
        window.WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual;
        window.Position = new PixelPoint(-2400, 40);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { Args: [_, var folder, var log] }) Smoke.Run(studio, window, folder, log);
    }
}
