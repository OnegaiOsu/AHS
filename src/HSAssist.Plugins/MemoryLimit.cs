using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HSAssist.Plugins;

/// <summary>
/// The most memory one plug-in host may have, its plug-ins' included: a plug-in that takes more and more ends the host, and not every
/// program on the computer. Windows holds it to that (a job object around that one process; programs a plug-in starts are not in it).
/// </summary>
internal sealed class MemoryLimit : IDisposable
{
    /// <summary>This part of the computer's memory, but never less than <see cref="Least"/>. A large project takes 6 to 7 GB.</summary>
    internal const double Share = 0.5;
    internal const long Least = 8L << 30;

    internal static long For(long memory) => Math.Max(Least, (long)(memory * Share));
    /// <summary>For the checks: another one.</summary>
    internal static long? Instead { get; set; }

    private nint _job, _port;
    private bool _reached;
    private readonly object _gate = new();
    public long Bytes { get; }

    private MemoryLimit(long bytes) => Bytes = bytes;

    /// <summary>Puts a limit on a process; null when Windows does not let it (then it runs without one).</summary>
    public static MemoryLimit? On(Process process)
    {
        if (!GetPhysicallyInstalledSystemMemory(out long kilobytes)) kilobytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 10;
        var limit = new MemoryLimit(Instead ?? For(kilobytes << 10));
        if (limit.Set(process)) return limit;
        limit.Dispose();
        return null;
    }

    private bool Set(Process process)
    {
        _job = CreateJobObjectW(0, 0);
        _port = CreateIoCompletionPort(-1, 0, 0, 1);
        if (_job == 0 || _port == 0) return false;
        var told = new Association { Port = _port };
        var limits = new ExtendedLimits { Flags = ProcessMemory | SilentBreakaway, ProcessMemoryLimit = (nuint)Bytes };
        return SetInformationJobObject(_job, 7, ref told, Marshal.SizeOf<Association>())
            && SetInformationJobObject(_job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>())
            && AssignProcessToJobObject(_job, process.Handle);
    }

    /// <summary>The process asked for more than it may have.</summary>
    public bool Reached
    {
        get
        {
            lock (_gate)
            {
                while (_port != 0 && GetQueuedCompletionStatus(_port, out uint message, out _, out _, 0)) _reached |= message == OverProcessMemory;
                return _reached;
            }
        }
    }

    /// <summary>The limit stays on the process for as long as that runs.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_job != 0) CloseHandle(_job);
            if (_port != 0) CloseHandle(_port);
            _job = _port = 0;
        }
    }

    private const uint ProcessMemory = 0x100, SilentBreakaway = 0x1000, OverProcessMemory = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct Association { public nint Key, Port; }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint Flags;
        public nuint LeastWorkingSet, MostWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Others, ReadBytes, WrittenBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long kilobytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateIoCompletionPort(nint file, nint existing, nuint key, uint threads);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int what, ref Association value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int what, ref ExtendedLimits value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetQueuedCompletionStatus(nint port, out uint message, out nuint key, out nint overlapped, uint wait);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
