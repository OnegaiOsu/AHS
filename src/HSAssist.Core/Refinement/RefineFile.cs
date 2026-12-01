using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Pipeline;

namespace HSAssist.Core.Refinement;

/// <summary>
/// A song's refine.json: which samples each lane uses and the user's fixes. Until the lane editor
/// exists this is written by hand; the editor will write the same file.
/// <code>
/// {
///   "samples": { "kick": ["D:\Samples\kick.wav"], "clap": ["D:\Samples\clap.wav"] },
///   "kickPitchBank": [-4, -2, 2, 4],
///   "corrections": { "kick": { "add": [12.34], "reject": [56.78] } }
/// }
/// </code>
/// </summary>
public sealed class RefineFile
{
    public const string DefaultName = "refine.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [JsonPropertyName("samples")] public Dictionary<string, List<string>> Samples { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("kickPitchBank")] public List<double>? KickPitchBank { get; init; }
    [JsonPropertyName("corrections")] public SongCorrections Corrections { get; init; } = new();

    public static RefineFile Load(string path)
    {
        var file = JsonSerializer.Deserialize<RefineFile>(File.ReadAllText(path), Options)
                   ?? throw new InvalidDataException($"{path} is empty.");
        foreach (var (lane, paths) in file.Samples)
        {
            if (!SampleRefinement.LaneNames.Contains(lane, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"{path}: unknown lane '{lane}'. Lanes: {string.Join(", ", SampleRefinement.LaneNames)}.");
            foreach (string sample in paths)
                if (!File.Exists(sample))
                    throw new FileNotFoundException($"{path}: sample for '{lane}' not found.", sample);
        }
        return file;
    }

    public SongRefinement ToSongRefinement() => new(
        Samples.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase),
        Corrections,
        KickPitchBank);
}
