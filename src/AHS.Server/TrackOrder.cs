using System.Text.Json;

namespace HSAssist.Server;

/// <summary>
/// order.json in the project folder: the tracks from the top, sample lanes and MIDI tracks mixed (a lane's id, or "midi:" and
/// a track's id). refine.json and midi.json still hold each kind's own order; this says how the two are interleaved. Without
/// the file (a project from before it, or one where nothing was moved) the MIDI tracks come after the lanes.
/// </summary>
public static class TrackOrder
{
    public const string FileName = "order.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HSAssist.Core.IO.FileCache<IReadOnlyList<string>> Files = new(Read);

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, FileName);

    private static IReadOnlyList<string> Read(string path) => HSAssist.Core.IO.DamagedFile.Read(path, Parse) ?? [];

    /// <summary>The file's order, null without one; a damaged file throws a <see cref="JsonException"/>.</summary>
    internal static List<string>? Parse(string path) => HSAssist.Core.IO.DamagedFile.Parse<List<string>>(path, Json);

    public static bool IsMidi(string track) => track.StartsWith("midi:", StringComparison.Ordinal);

    /// <summary>The project's tracks from the top, a group's together.</summary>
    public static List<string> Of(ProjectSession p) => Of(p, MidiTracks.Read(p).Tracks.Select(t => t.Lane));

    /// <param name="p">The project.</param>
    /// <param name="midi">Its MIDI tracks as they are now ("midi:m1"), in their own order.</param>
    public static List<string> Of(ProjectSession p, IEnumerable<string> midi) =>
        [.. TrackGroups.Units(Merge(Files.Get(PathOf(p)), [.. p.Instruments], [.. midi]), TrackGroups.Load(p)).SelectMany(u => u.Lanes)];

    public static void Save(ProjectSession p, IReadOnlyList<string> order) => HSAssist.Core.IO.AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(order, Json));

    /// <summary>
    /// The saved order with today's tracks: ones that are gone left out, a new one right after the track before it in its own
    /// kind's order (a copy sits under its original), and each kind in its own order.
    /// </summary>
    public static List<string> Merge(IReadOnlyList<string> saved, IReadOnlyList<string> lanes, IReadOnlyList<string> midi)
    {
        var existing = new HashSet<string>(lanes.Concat(midi), StringComparer.OrdinalIgnoreCase);
        var order = saved.Where(existing.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int At(string track) => order.FindIndex(x => x.Equals(track, StringComparison.OrdinalIgnoreCase));
        void Add(IReadOnlyList<string> kind, int first)
        {
            for (int i = 0; i < kind.Count; i++)
                if (At(kind[i]) < 0) order.Insert(i > 0 ? At(kind[i - 1]) + 1 : first >= 0 ? first : order.Count, kind[i]);
        }
        Add(lanes, 0);
        Add(midi, midi.Select(At).Where(i => i >= 0).DefaultIfEmpty(-1).Min());
        // Each kind's places, filled in its own order.
        int lane = 0, track = 0;
        return [.. order.Select(x => IsMidi(x) ? midi[track++] : lanes[lane++])];
    }
}
