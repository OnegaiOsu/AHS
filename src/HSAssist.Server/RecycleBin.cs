using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HSAssist.Server;

/// <summary>
/// Moves a folder to the Windows Recycle Bin, or not at all: what the bin cannot take stays where it is. Windows itself
/// would delete it for good then (a network or removable drive, a bin that is switched off or too small).
/// </summary>
public static class RecycleBin
{
    /// <summary>Null when the folder is in the bin now, else why it is still in its place.</summary>
    public static string? Move(string folder)
    {
        if (Unavailable(folder) is { } reason) return reason;
        string? problem = "Windows did not answer.";
        // The shell's file operations need a thread of this kind.
        var thread = new Thread(() =>
        {
            try { problem = Recycle(folder); }
            catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException or ArgumentException) { problem = InUse; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return problem;
    }

    private const string InUse = "a file in it is in use by another program.";
    private const string NoBin = "its drive has no Recycle Bin that can take it, and AHS does not delete a project for good.";

    /// <summary>Why the bin cannot take the folder, as far as Windows says beforehand (null: it should).</summary>
    private static string? Unavailable(string folder)
    {
        string? root = Path.GetPathRoot(folder);
        if (root is not { Length: 3 } || new DriveInfo(root).DriveType != DriveType.Fixed) return NoBin;
        var volume = new char[64];
        if (!GetVolumeNameForVolumeMountPoint(root, volume, volume.Length)) return NoBin;
        string name = new string(volume).Split('\0')[0];
        if (name.IndexOf('{') is >= 0 and var open && name.IndexOf('}') is var close && close > open)
        {
            // The bin's own properties: "don't move files to the Recycle Bin", and its size in MB.
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{name[open..(close + 1)]}");
            if (key?.GetValue("NukeOnDelete") is int and not 0) return NoBin;
            if (key?.GetValue("MaxCapacity") is int size && size >= 0 && SizeOf(folder) > size * 1048576L) return "it is larger than the Recycle Bin, and AHS does not delete a project for good.";
        }
        return null;
    }

    private static long SizeOf(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static string? Recycle(string folder)
    {
        var operation = (IFileOperation)new FileOperation();
        var item = IntPtr.Zero;
        var watch = new Watch();
        try
        {
            // No questions and no windows; into the bin only; nothing done when one part fails.
            operation.SetOperationFlags(NoUi | AddUndoRecord | RecycleOnDelete | EarlyFailure);
            var kind = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(folder, IntPtr.Zero, ref kind, out item));
            operation.DeleteItem(item, watch);
            int result = operation.PerformOperations();
            bool stopped = operation.GetAnyOperationsAborted();
            if (watch.Refused) return NoBin;
            return result < 0 || stopped || Directory.Exists(folder) ? InUse : null;
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.Release(item);
            Marshal.FinalReleaseComObject(operation);
        }
    }

    private const uint NoUi = 0x0004 | 0x0010 | 0x0200 | 0x0400, AddUndoRecord = 0x20000000, RecycleOnDelete = 0x00080000, EarlyFailure = 0x00100000;
    /// <summary>Set for each item that goes into the bin; an item without it would be deleted for good.</summary>
    private const uint DeleteRecycles = 0x80;
    private const int Abort = unchecked((int)0x80004004);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, [Out] char[] volume, int length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid kind, out IntPtr item);

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation { }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink sink);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IntPtr item, IntPtr folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void MoveItems(IntPtr items, IntPtr folder);
        void CopyItem(IntPtr item, IntPtr folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void CopyItems(IntPtr items, IntPtr folder);
        void DeleteItem(IntPtr item, IFileOperationProgressSink? sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
        [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
        [PreserveSig] int PreNewItem(uint flags, IntPtr folder, IntPtr name);
        [PreserveSig] int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    /// <summary>Asked before each item goes: one that would not land in the bin stops the whole operation.</summary>
    private sealed class Watch : IFileOperationProgressSink
    {
        public bool Refused { get; private set; }

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            if ((flags & DeleteRecycles) != 0) return 0;
            Refused = true;
            return Abort;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => 0;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => 0;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => 0;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => 0;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => 0;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => 0;
        public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created) => 0;
        public int PreNewItem(uint flags, IntPtr folder, IntPtr name) => 0;
        public int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }
}
