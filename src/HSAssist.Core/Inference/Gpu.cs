using System.Diagnostics;
using System.Globalization;

namespace HSAssist.Core.Inference;

/// <summary>Live GPU name, memory and load, read from nvidia-smi (null when it is not available).</summary>
public sealed record Gpu(string Name, int UsedMiB, int TotalMiB, int UtilizationPercent)
{
    public static Gpu? Query()
    {
        try
        {
            var info = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null) return null;
            string line = process.StandardOutput.ReadLine() ?? "";
            process.WaitForExit(2000);
            var f = line.Split(',', StringSplitOptions.TrimEntries);
            return f.Length < 4 ? null : new Gpu(f[0],
                int.Parse(f[1], CultureInfo.InvariantCulture), int.Parse(f[2], CultureInfo.InvariantCulture),
                int.Parse(f[3], CultureInfo.InvariantCulture));
        }
        catch (Exception)
        {
            return null;   // no NVIDIA driver tools: simply no gauge
        }
    }
}
