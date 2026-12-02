using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;

namespace HSAssist.Core.Sounds;

/// <summary>One group as saved: its clips (indexes into the board's clips), what the user called it, and its sample.</summary>
public sealed class SoundGroupEntry
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("clips")] public List<int> Clips { get; set; } = [];
    /// <summary>Sample lanes it plays (e.g. ["kick"], ["kick", "hat"] for both at once), ["ignore"] for not a drum, empty when not decided.</summary>
    [JsonPropertyName("lanes")] public List<string> Lanes { get; set; } = [];
    [JsonPropertyName("sample")] public string? Sample { get; set; }
    /// <summary>The sample was picked automatically (closest library one-shot); a user's pick clears this.</summary>
    [JsonPropertyName("sampleAuto")] public bool SampleAuto { get; set; }
    /// <summary>Clips that sounded like no group (kept together so the user can sort or ignore them).</summary>
    [JsonPropertyName("unsorted")] public bool Unsorted { get; set; }
}

/// <summary>sounds.json: the clip times and the user's groups.</summary>
public sealed class SoundBoardFile
{
    public const string DefaultName = "sounds.json";

    [JsonPropertyName("clips")] public List<double> ClipTimes { get; set; } = [];
    [JsonPropertyName("levels")] public List<double> ClipLevels { get; set; } = [];
    [JsonPropertyName("groups")] public List<SoundGroupEntry> Groups { get; set; } = [];
    [JsonPropertyName("nextId")] public int NextId { get; set; } = 1;
}

/// <summary>
/// A song's drum hits grouped by sound, as the user works on them: they listen to each group, split
/// the ones that mix two sounds, merge the ones that are the same, and name each one (a lane, both
/// lanes for hits that are two drums at once, or "ignore"), optionally with a sample to play it.
/// Named groups then become the hits of their lanes. Volume automation does not move a hit between
/// groups, because the sound descriptions leave loudness out.
/// </summary>
public sealed class SoundBoard
{
    public const string Ignore = "ignore";

    private readonly List<float[]> _shapes;

    private SoundBoard(SoundBoardFile file, List<float[]> shapes)
    {
        File = file;
        _shapes = shapes;
    }

    public SoundBoardFile File { get; }
    public IReadOnlyList<double> ClipTimes => File.ClipTimes;
    public IReadOnlyList<float[]> Shapes => _shapes;

    /// <summary>Cuts the drum stem into clips and groups them automatically.</summary>
    public static SoundBoard Build(AudioBuffer drumStem, CancellationToken cancellationToken = default)
    {
        var clips = ClipExtractor.Extract(drumStem, cancellationToken: cancellationToken);
        var shapes = clips.Select(c => c.Shape).ToList();
        var grouping = SoundGroups.Auto(SoundTree.Build(shapes, cancellationToken), shapes);
        var file = new SoundBoardFile
        {
            ClipTimes = clips.Select(c => Math.Round(c.Time, 5)).ToList(),
            ClipLevels = clips.Select(c => Math.Round(c.LevelDb, 2)).ToList(),
        };
        foreach (var group in grouping.Groups)
            file.Groups.Add(new SoundGroupEntry { Id = file.NextId++, Clips = group.Clips.ToList() });
        if (grouping.Unsorted.Count > 0)
            file.Groups.Add(new SoundGroupEntry { Id = file.NextId++, Clips = grouping.Unsorted.ToList(), Unsorted = true });
        return new SoundBoard(file, shapes);
    }

    /// <summary>Reopens saved groups; the clip descriptions are recomputed from the stem (a second or two).</summary>
    public static SoundBoard Load(string path, AudioBuffer drumStem)
    {
        var file = JsonSerializer.Deserialize<SoundBoardFile>(System.IO.File.ReadAllText(path)) ?? new SoundBoardFile();
        var mel = MelFeatures.Compute(drumStem);
        var shapes = file.ClipTimes.Select(t => ClipExtractor.Shape(mel, t)).ToList();
        return new SoundBoard(file, shapes);
    }

    public void Save(string path) => System.IO.File.WriteAllText(path, ToJson());

    public string ToJson() => JsonSerializer.Serialize(File, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>
    /// The board with another saved state (an undo step). The clip descriptions are reused when the
    /// clips are the same ones, so this takes no time; otherwise they are recomputed from the stem.
    /// </summary>
    public static SoundBoard FromJson(string json, AudioBuffer drumStem, SoundBoard? current)
    {
        var file = JsonSerializer.Deserialize<SoundBoardFile>(json) ?? new SoundBoardFile();
        if (current is not null && current.File.ClipTimes.SequenceEqual(file.ClipTimes))
            return new SoundBoard(file, current._shapes);
        var mel = MelFeatures.Compute(drumStem);
        return new SoundBoard(file, file.ClipTimes.Select(t => ClipExtractor.Shape(mel, t)).ToList());
    }

    public SoundGroupEntry Group(int id) =>
        File.Groups.FirstOrDefault(g => g.Id == id) ?? throw new ArgumentException($"No sound group {id}.");

    /// <summary>The group's most typical clip.</summary>
    public int Medoid(SoundGroupEntry group) => SoundGroups.Describe(-1, group.Clips, _shapes).Medoid;

    /// <summary>
    /// Splits a group in two along its own sound tree: the first split, going down from the top, where
    /// both sides hold at least 5 % of the group (and 2 clips). Odd clips peeled off above that go to
    /// whichever side's typical clip they are closer to; otherwise a split would just remove one oddity.
    /// </summary>
    public (SoundGroupEntry A, SoundGroupEntry B) Split(int id)
    {
        var group = Group(id);
        if (group.Clips.Count < 2) throw new ArgumentException("A group of one clip cannot be split.");
        var shapes = group.Clips.Select(c => _shapes[c]).ToList();
        var tree = SoundTree.Build(shapes);
        int minSide = Math.Max(2, (int)Math.Ceiling(0.05 * group.Clips.Count));
        int node = tree.Root;
        var peeled = new List<int>();
        int sideA, sideB;
        while (true)
        {
            var (l, r) = tree.Children(node);
            int small = tree.Size(l) <= tree.Size(r) ? l : r, big = small == l ? r : l;
            if (tree.Size(small) >= minSide || tree.IsLeaf(big)) { sideA = big; sideB = small; break; }
            peeled.AddRange(tree.ClipsUnder(small));
            node = big;
        }
        var clipsA = tree.ClipsUnder(sideA).ToList();
        var clipsB = tree.ClipsUnder(sideB).ToList();
        int medoidA = SoundGroups.Describe(-1, clipsA, shapes).Medoid, medoidB = SoundGroups.Describe(-1, clipsB, shapes).Medoid;
        foreach (int clip in peeled)
            (ClipExtractor.Distance(shapes[clip], shapes[medoidA]) <= ClipExtractor.Distance(shapes[clip], shapes[medoidB]) ? clipsA : clipsB).Add(clip);

        var a = new SoundGroupEntry { Id = File.NextId++, Lanes = [.. group.Lanes], Sample = group.Sample, SampleAuto = group.SampleAuto, Unsorted = group.Unsorted,
                                      Clips = clipsA.Select(i => group.Clips[i]).Order().ToList() };
        var b = new SoundGroupEntry { Id = File.NextId++, Lanes = [.. group.Lanes], Sample = group.Sample, SampleAuto = group.SampleAuto, Unsorted = group.Unsorted,
                                      Clips = clipsB.Select(i => group.Clips[i]).Order().ToList() };
        if (a.Clips.Count < b.Clips.Count) (a, b) = (b, a);
        int at = File.Groups.IndexOf(group);
        File.Groups[at] = a;
        File.Groups.Insert(at + 1, b);
        return (a, b);
    }

    /// <summary>Puts <paramref name="otherId"/>'s clips into <paramref name="id"/> (which keeps its name and sample).</summary>
    public SoundGroupEntry Merge(int id, int otherId)
    {
        if (id == otherId) throw new ArgumentException("Pick two different groups.");
        var group = Group(id);
        var other = Group(otherId);
        group.Clips = group.Clips.Concat(other.Clips).Order().ToList();
        group.Unsorted &= other.Unsorted;
        File.Groups.Remove(other);
        return group;
    }

    public void SetLanes(int id, IReadOnlyList<string> lanes)
    {
        foreach (string lane in lanes)
            if (lane != Ignore && !SampleRefinement.LaneNames.Contains(lane, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"Unknown lane '{lane}'.");
        Group(id).Lanes = lanes.Select(l => l.ToLowerInvariant()).Distinct().ToList();
    }

    public void SetSample(int id, string? sample)
    {
        var group = Group(id);
        group.Sample = sample;
        group.SampleAuto = false;
    }

    /// <summary>
    /// Gives every group without a sample of the user's own the one-shot closest to its sound, among
    /// the candidates for its lanes (drum one-shots for the lanes it is named for; any drum one-shot
    /// while it has no name). Re-picked after a split or a rename; a user's pick is never replaced.
    /// Only reads the library.
    /// </summary>
    public void AutoPickSamples(Func<IReadOnlyList<string>, IReadOnlyList<SampleShape>> candidates)
    {
        foreach (var group in File.Groups.Where(g => g.Clips.Count > 0 && (g.Sample is null || g.SampleAuto)))
        {
            if (group.Lanes.Contains(Ignore)) continue;
            var best = SampleShapes.Rank(_shapes[Medoid(group)], candidates(group.Lanes), 1);
            if (best.Count == 0) continue;
            group.Sample = best[0].Sample.Path;
            group.SampleAuto = true;
        }
    }

    /// <summary>Lanes that at least one group is named for: their hits come from the groups.</summary>
    public HashSet<string> NamedLanes() =>
        File.Groups.SelectMany(g => g.Lanes).Where(l => l != Ignore).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The hits of the named groups: one per clip and lane. Loudness is the clip's level against the
    /// group's loud clips, so automation shows in the velocities. The group's sample rides along on
    /// its first lane; a group named for two drums at once plays its one sample once, so its other
    /// lanes' hits are silent (they still go to MIDI).
    /// </summary>
    public List<DrumHit> ToHits()
    {
        var hits = new List<DrumHit>();
        foreach (var group in File.Groups)
        {
            var lanes = group.Lanes.Where(l => l != Ignore).ToList();
            if (lanes.Count == 0 || group.Clips.Count == 0) continue;
            var levels = group.Clips.Select(c => File.ClipLevels[c]).Order().ToList();
            double loud = levels[(int)(0.9 * (levels.Count - 1))];
            foreach (int clip in group.Clips)
            {
                double velocity = Math.Clamp(1 + (File.ClipLevels[clip] - loud) / 36, 0.05, 1);
                for (int l = 0; l < lanes.Count; l++)
                    hits.Add(new DrumHit(LaneOf(lanes[l]), File.ClipTimes[clip], velocity, 1)
                    {
                        Flag = "sound-group",
                        Sample = l == 0 ? group.Sample : null,
                        Silent = l > 0 && group.Sample is not null,
                    });
            }
        }
        return hits.OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList();
    }

    /// <summary>The drum lane a sample lane's hits are written to.</summary>
    public static DrumLane LaneOf(string lane) => lane.ToLowerInvariant() switch
    {
        "kick" => DrumLane.Kick,
        "snare" => DrumLane.Snare,
        "clap" => DrumLane.Clap,
        "hat" => DrumLane.ClosedHat,
        "openhat" => DrumLane.OpenHat,
        "crash" => DrumLane.Crash,
        "ride" => DrumLane.Ride,
        "tom" => DrumLane.MidTom,
        _ => throw new ArgumentException($"Unknown lane '{lane}'."),
    };
}
