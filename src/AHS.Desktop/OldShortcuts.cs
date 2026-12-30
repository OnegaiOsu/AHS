using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace AHS.Desktop;

/// <summary>
/// Shortcuts the user made to the app while its program was HSAssist.exe (up to 0.2.3), such as the one on the taskbar: they are led to AHS.exe.
/// The ones Setup made are Setup's own work.
/// </summary>
internal static class OldShortcuts
{
    private const string OldProgram = "HSAssist.exe", Program = "AHS.exe";

    /// <summary>The desktop, the taskbar and the Start menu of this user.</summary>
    private static string[] Folders =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch"),
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
    ];

    public static void Lead() => Lead(AppContext.BaseDirectory, Folders);

    /// <summary>Leads the shortcuts in these folders to the program in <paramref name="installed"/>, if they go to the old one there and it is gone. Returns how many.</summary>
    internal static int Lead(string installed, IReadOnlyList<string> folders)
    {
        string old = Path.Combine(installed, OldProgram), now = Path.Combine(installed, Program);
        if (File.Exists(old) || !File.Exists(now)) return 0;
        int led = 0;
        // Windows' shortcuts want a thread like the one of a window.
        var thread = new Thread(() =>
        {
            foreach (string folder in folders.Where(Directory.Exists))
                foreach (string file in Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions { RecurseSubdirectories = folder != folders[0], IgnoreInaccessible = true }))
                    try { if (Names(file) && Lead(file, old, now)) led++; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException) { /* it stays as it is */ }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return led;
    }

    /// <summary>The old program's name is somewhere in the file: only then is it worth a closer look.</summary>
    private static bool Names(string file) =>
        new FileInfo(file).Length < 1 << 20 && Encoding.Latin1.GetString(File.ReadAllBytes(file)).Replace("\0", "").Contains(OldProgram, StringComparison.OrdinalIgnoreCase);

    private static bool Lead(string file, string old, string now)
    {
        var link = (IShellLink)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(file, 2);            // to read and write
            var text = new StringBuilder(1024);
            link.GetPath(text, text.Capacity, 0, 0);
            if (!Same(text, old)) return false;
            link.SetPath(now);
            link.GetIconLocation(text, text.Capacity, out int icon);
            if (Same(text, old)) link.SetIconLocation(now, icon);
            ((IPersistFile)link).Save(file, true);
            return true;
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    private static bool Same(StringBuilder path, string old) =>
        path.Length > 0 && string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.ToString())), Path.GetFullPath(old), StringComparison.OrdinalIgnoreCase);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint found, uint how);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint how);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
