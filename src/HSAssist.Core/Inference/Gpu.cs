using System.Diagnostics;
using System.Globalization;

namespace HSAssist.Core.Inference;

/// <summary>Live GPU name, memory and load, read from nvidia-smi (null when it is not available).</summary>
public sealed record Gpu(string Name, int UsedMiB, int TotalMiB, int UtilizationPercent)
{
    /// <summary>The first line nvidia-smi says about the cards (the errors it has come on the same way).</summary>
    private static string Ask(string fields, int seconds) => FirstLine("nvidia-smi", $"--query-gpu={fields} --format=csv,noheader,nounits", seconds);

    /// <summary>What a program says first. One that says nothing for so long is stopped: a driver that hangs must not take AHS along.</summary>
    /// <exception cref="IOException">It said nothing in that time.</exception>
    internal static string FirstLine(string program, string arguments, int seconds)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
        if (process is null) return "";
        var line = process.StandardOutput.ReadLineAsync();
        if (line.Wait(TimeSpan.FromSeconds(seconds)))
        {
            process.WaitForExit(2000);
            return line.Result ?? "";
        }
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { /* it just ended, or can't be */ }
        throw new IOException($"{program} did not answer for {seconds} s.");
    }

    /// <summary>What stands between this computer and the GPU pack.</summary>
    public enum Fit { Fits, OldDriver, OldCard, NoCard }

    /// <summary>The oldest driver that runs the pack's CUDA (13), and the oldest cards it is made for: GTX 16 and RTX.</summary>
    public const int Driver = 580;
    private const double Capability = 7.5;

    /// <summary>Whether the GPU pack runs here.</summary>
    public static Fit FitNow()
    {
        try { return FitOf(Ask("driver_version,compute_cap", 10)); }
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
            string line = Ask("name,memory.used,memory.total,utilization.gpu", 2);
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
