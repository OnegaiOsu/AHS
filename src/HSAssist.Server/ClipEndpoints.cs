using System.Text.Json;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// Each lane's sample box (start, end and gain of its sample), saved as clips.json in the
/// project. The export bakes it into the bounced sample; the player applies it live.
/// </summary>
public static class ClipEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public const string FileName = "clips.json";
    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, FileName);

    private static readonly HSAssist.Core.IO.FileCache<Dictionary<string, SampleTrim>> Files = new(Read);
    private static readonly object Gate = new();

    public static Dictionary<string, SampleTrim> Load(ProjectSession p) => new(Files.Get(PathOf(p)), StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, SampleTrim> Read(string path)
    {
        Dictionary<string, SampleTrim>? saved = null;
        try { if (File.Exists(path)) saved = JsonSerializer.Deserialize<Dictionary<string, SampleTrim>>(HSAssist.Core.IO.AtomicFile.ReadAllText(path), Json); }
        catch (JsonException) { /* damaged: no boxes, rather than a project that does not play */ }
        return new Dictionary<string, SampleTrim>(saved ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A lane's sample box (start and end in ms, 0 = the sample's end; gain in dB); a neutral box is removed.</summary>
    public static Dictionary<string, SampleTrim> Save(ProjectSession p, string lane, SampleTrim trim)
    {
        if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"No lane {lane}.");
        if (trim.StartMs < 0 || trim.EndMs < 0 || (trim.EndMs > 0 && trim.EndMs <= trim.StartMs) || trim.GainDb is < -60 or > 24)
            throw new ArgumentException("Start and end are milliseconds into the sample (end after start, 0 = its end); gain is -60 to +24 dB.");
        lock (Gate)
        {
            var clips = Load(p);
            if (trim.Neutral) clips.Remove(lane); else clips[lane] = trim;
            HSAssist.Core.IO.AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(clips, Json));
            return clips;
        }
    }
}
