using AHS.Core.Platform;

namespace AHS.Desktop.Tests;

/// <summary>What the user made or set for the app while it was HSAssist.</summary>
public sealed class OldShortcutsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("shortcuts-").FullName;
    private string App => Path.Combine(_root, "App");
    private string Desktop => Path.Combine(_root, "Desktop");
    private string Taskbar => Path.Combine(_root, "Quick Launch", "User Pinned", "TaskBar");

    public OldShortcutsTests()
    {
        foreach (string folder in new[] { App, Desktop, Taskbar, Path.Combine(_root, "Elsewhere") }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(App, "AHS.exe"), "");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private int Lead() => OldShortcuts.Lead(App, [Desktop, Path.Combine(_root, "Quick Launch"), Path.Combine(_root, "not there")]);

    /// <summary>With Windows' own means, on a thread as they want it.</summary>
    private static T Shell<T>(Func<dynamic, T> what)
    {
        T result = default!;
        var thread = new Thread(() => result = what(Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static string Make(string folder, string target, string arguments = "", string? icon = null) => Shell(shell =>
    {
        string file = Path.Combine(folder, "AHS.lnk");
        var link = shell.CreateShortcut(file);
        link.TargetPath = target;
        link.Arguments = arguments;
        link.Description = "Hitsounds";
        if (icon is not null) link.IconLocation = icon;
        link.Save();
        return file;
    });

    private static (string Target, string Arguments, string Description, string Icon) Read(string file) => Shell(shell =>
    {
        var link = shell.CreateShortcut(file);
        return ((string)link.TargetPath, (string)link.Arguments, (string)link.Description, (string)link.IconLocation);
    });

    [Fact]
    public void Shortcuts_to_the_old_program_go_to_the_new_one_and_keep_the_rest()
    {
        string old = Path.Combine(App, "HSAssist.exe"), now = Path.Combine(App, "AHS.exe");
        string desktop = Make(Desktop, old, "\"D:\\a project\"", old + ",0"), pinned = Make(Taskbar, old);

        Assert.Equal(2, Lead());

        Assert.Equal((now, "\"D:\\a project\"", "Hitsounds", now + ",0"), Read(desktop));
        Assert.Equal(now, Read(pinned).Target);
        Assert.Equal(0, Lead());
    }

    [Fact]
    public void Other_shortcuts_are_not_touched()
    {
        // Another copy of it, somewhere else, and one that only has the name in it.
        string other = Make(Desktop, Path.Combine(_root, "Elsewhere", "HSAssist.exe")), named = Make(Taskbar, Path.Combine(App, "AHS.exe"), "HSAssist.exe");
        byte[] before = File.ReadAllBytes(other), alsoBefore = File.ReadAllBytes(named);
        Assert.Equal(0, Lead());
        Assert.Equal(before, File.ReadAllBytes(other));
        Assert.Equal(alsoBefore, File.ReadAllBytes(named));
    }

    [Fact]
    public void While_the_old_program_is_there_they_stay()
    {
        string old = Path.Combine(App, "HSAssist.exe");
        File.WriteAllText(old, "");
        string file = Make(Desktop, old);
        Assert.Equal(0, Lead());
        Assert.Equal(old, Read(file).Target);
    }

    /// <summary>A script from before the new name must not end up in the user's own settings and projects.</summary>
    [Fact]
    public void A_folder_given_under_the_old_name_counts()
    {
        Assert.Null(UserFolders.Given("NAME_TEST"));
        Environment.SetEnvironmentVariable("HSASSIST_NAME_TEST", "old");
        Assert.Equal("old", UserFolders.Given("NAME_TEST"));
        Environment.SetEnvironmentVariable("AHS_NAME_TEST", "new");
        Assert.Equal("new", UserFolders.Given("NAME_TEST"));
    }
}
