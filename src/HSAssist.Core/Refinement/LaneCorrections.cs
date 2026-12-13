using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSAssist.Core.Refinement;

/// <summary>One lane's hits, in seconds of the original audio.</summary>
public sealed class LaneCorrections
{
    /// <summary>The lane's hits: every hit is placed by the user (or pasted, or kept from an upgraded project).</summary>
    [JsonPropertyName("hits")] public List<PlacedHit> Hits { get; set; } = [];

    // Read only, from projects of before placed-only hits (their upgrade turns these into Hits).
    [JsonPropertyName("add")] public List<double>? Add { get; set; }
    [JsonPropertyName("reject")] public List<double>? Reject { get; set; }
    [JsonPropertyName("confirm")] public List<double>? Confirm { get; set; }
}

/// <summary>A hit on a lane: its time in seconds of the song (before snapping) and velocity 0..1.</summary>
public sealed record PlacedHit([property: JsonPropertyName("t")] double Time, [property: JsonPropertyName("v")] double Velocity = 0.8);

/// <summary>Per-song corrections, keyed by lane name (kick, snare, clap, hat, openhat, crash, ride, tom).</summary>
public sealed class SongCorrections : Dictionary<string, LaneCorrections>
{
    public SongCorrections() : base(StringComparer.OrdinalIgnoreCase) { }

    public static SongCorrections Load(string path) =>
        JsonSerializer.Deserialize<SongCorrections>(File.ReadAllText(path)) ?? new SongCorrections();
}

/// <summary>One section's span in seconds and the samples (and optional fixed thresholds) its lanes use.</summary>
public sealed record SectionPlan(string Name, double Start, double End,
                                 IReadOnlyDictionary<string, IReadOnlyList<string>> Samples,
                                 IReadOnlyDictionary<string, double>? Thresholds = null);

