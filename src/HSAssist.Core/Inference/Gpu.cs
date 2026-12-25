using System.Diagnostics;
using System.Globalization;

namespace HSAssist.Core.Inference;

/// <summary>Live GPU name, memory and load, read from nvidia-smi (null when it is not available).</summary>
public sealed record Gpu(string Name, int UsedMiB, int TotalMiB, int UtilizationPercent)
{
    /// <summary>The first line nvidia-smi says about the cards (the errors it has come on the same way).</summary>
    private static string Ask(string fields)
    {
        var info = new ProcessStartInfo("nvidia-smi", $"--query-gpu={fields} --format=csv,noheader,nounits")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info);
        string line = process?.StandardOutput.ReadLine() ?? "";
        process?.WaitForExit(2000);
        return line;
    }

    /// <summary>What stands between this computer and the GPU pack.</summary>
    public enum Fit { Fits, OldDriver, OldCard, NoCard }

    /// <summary>The oldest driver that runs the pack's CUDA (13), and the oldest cards it is made for: GTX 16 and RTX.</summary>
    public const int Driver = 580;
    private const double Capability = 7.5;

    /// <summary>Whether the GPU pack runs here.</summary>
    public static Fit FitNow()
    {
        try { return FitOf(Ask("driver_version,compute_cap")); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return Fit.NoCard; }        // no NVIDIA driver tools
    }

    /// <param name="line">"581.29, 8.9"; a driver that does not know the second one says so instead: it is too old in any case.</param>
    internal static Fit FitOf(string line)
    {
        if (line.Contains("compute_cap", StringComparison.Ordinal)) return Fit.OldDriver;
        if (line.Split(',', StringSplitOptions.TrimEntries) is not [var driver, var card]
            || !double.TryParse(card, CultureInfo.InvariantCulture, out double capability) || !int.TryParse(driver.Split('.')[0], CultureInfo.InvariantCulture, out int version)) return Fit.NoCard;
        return capability < Capability ? Fit.OldCard : version < Driver ? Fit.OldDriver : Fit.Fits;
    }

    public static Gpu? Query()
    {
        try
        {
            string line = Ask("name,memory.used,memory.total,utilization.gpu");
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
