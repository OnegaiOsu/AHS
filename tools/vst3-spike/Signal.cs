using System.Security.Cryptography;
using System.Text.Json;

/// <summary>The spike's test signal, render comparison and result record.</summary>
static class Signal
{
    public const int Rate = 44100;
    public const int Block = 512;
    public const int Frames = 2 * Rate;          // every render is 2 s: a 0.5 s one-shot and room for the tail

    /// <summary>A deterministic 0.5 s stereo one-shot: a decaying 110 Hz tone with a noise click, then silence.</summary>
    public static float[] OneShot()
    {
        var data = new float[Frames * 2];
        var random = new Random(1234);
        for (int i = 0; i < Rate / 2; i++)
        {
            double t = (double)i / Rate;
            double env = Math.Exp(-8 * t);
            double click = i < 441 ? (random.NextDouble() * 2 - 1) * (1 - i / 441.0) : 0;
            float v = (float)(0.5 * env * Math.Sin(2 * Math.PI * 110 * t) + 0.3 * click);
            data[2 * i] = v;
            data[2 * i + 1] = v * 0.9f;
        }
        return data;
    }

    public static string Hash(float[] data) =>
        Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan())))[..16];

    public static double MaxDiff(float[] a, float[] b) =>
        a.Length != b.Length ? double.PositiveInfinity : a.Zip(b, (x, y) => (double)Math.Abs(x - y)).DefaultIfEmpty(0).Max();

    public static double Peak(float[] a) => a.Length == 0 ? 0 : a.Max(x => (double)Math.Abs(x));

    public static void WriteWav(string path, float[] interleaved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer = new NAudio.Wave.WaveFileWriter(path, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        writer.WriteSamples(interleaved, 0, interleaved.Length);
    }

    public static float[] ReadWav(string path)
    {
        // Float WAV written by WriteWav: the data chunk is the interleaved samples.
        using var reader = new NAudio.Wave.WaveFileReader(path);
        var bytes = new byte[reader.Length];
        int read = reader.Read(bytes, 0, bytes.Length);
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, read)).ToArray();
    }
}

/// <summary>One library on one plug-in: each check's outcome in words, plus numbers.</summary>
sealed class CheckResult
{
    public string Library { get; set; } = "";
    public string Plugin { get; set; } = "";
    public string? Name { get; set; }
    public bool Instrument { get; set; }
    public Dictionary<string, string> Checks { get; set; } = [];
    public Dictionary<string, bool> Passed { get; set; } = [];
    public List<string> Notes { get; set; } = [];

    public void Pass(string check, string detail) { Checks[check] = detail; Passed[check] = true; }
    public void Fail(string check, string detail) { Checks[check] = detail; Passed[check] = false; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    public static CheckResult Load(string path) => JsonSerializer.Deserialize<CheckResult>(File.ReadAllText(path), Json)!;
}
