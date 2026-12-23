using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace HSAssist.Desktop;

/// <summary>What the app asks of Windows itself: attention for its taskbar button, and a folder shown in Explorer.</summary>
internal static class Shell
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public nint Window; public uint Flags; public uint Count; public uint Timeout; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    private const uint Tray = 2, UntilForeground = 12;

    /// <summary>How often it was asked to flash (the checks).</summary>
    internal static int Flashes { get; private set; }

    /// <summary>Flashes the app's button until its window is in front again; nothing when one of its windows is in front now.</summary>
    public static void Flash(Window window)
    {
        while (window.Owner is Window owner) window = owner;       // a dialog has no button of its own
        var windows = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [window, .. window.OwnedWindows];
        if (windows.Any(w => w.IsActive)) return;
        Flashes++;
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle.Handle, Flags = Tray | UntilForeground, Count = 0 };
        FlashWindowEx(ref info);
    }

    /// <summary>Opens Explorer with the file selected (a folder opens as itself).</summary>
    public static void Reveal(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"");
        try { System.Diagnostics.Process.Start(start)?.Dispose(); } catch (System.ComponentModel.Win32Exception) { }
    }
}
