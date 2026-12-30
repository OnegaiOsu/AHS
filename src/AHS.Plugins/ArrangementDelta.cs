namespace HSAssist.Plugins;

/// <summary>
/// Sends an edit as what changed: each lane (its definition and its hits) gets a 64-bit stamp, the lanes whose stamp is the
/// one the host already holds are left out of the next arrangement, and the host puts them back from what it has.
/// </summary>
public static class ArrangementDelta
{
    /// <summary>What the host was last given: one stamp per lane, one for the groups and Main, one for the added hitnormals, and the revision it answered.</summary>
    public sealed record Sent(Dictionary<string, long> Lanes, long Groups, int Revision, int HostGeneration, long Fill = 0);

    /// <summary>The message the host gives when it cannot rebuild a patch (it restarted, or something else loaded since).</summary>
    public const string NeedFull = "needs a full arrangement";

    private struct Fnv
    {
        private ulong _h;
        public Fnv() { _h = 14695981039346656037UL; }
        public void Add(long v) { for (int i = 0; i < 8; i++) { _h ^= (byte)(v >> (i * 8)); _h *= 1099511628211UL; } }
        public void Add(double v) => Add(BitConverter.DoubleToInt64Bits(v));
        public void Add(string? s)
        {
            if (s is null) { Add(-1L); return; }
            foreach (char c in s) { _h ^= c; _h *= 1099511628211UL; }
            Add((long)s.Length);
        }
        public readonly long Value => (long)_h;
    }

    private static void AddDevice(ref Fnv h, LiveDevice? d)
    {
        if (d is null) { h.Add(-2L); return; }
        h.Add(d.Id); h.Add(d.Path); h.Add(d.ClassId); h.Add(StateStamp(d.State)); h.Add(d.Bypass ? 1L : 0L);
    }

    private static void AddCurves(ref Fnv h, List<LiveCurve>? curves)
    {
        foreach (var c in curves ?? [])
        {
            h.Add(c.Device); h.Add(c.Parameter); h.Add(c.Step); h.Add((long)c.Times.Length); h.Add((long)c.Holds.Length);
            foreach (double t in c.Times) h.Add(t);
            foreach (double v in c.Values) h.Add(v);
            foreach (int i in c.Holds) h.Add((long)i);
        }
    }

    // A plug-in's state is up to megabytes of text and the same string from one edit to the next (chains.json is only
    // parsed again when it changed): each one is hashed once, and its hash goes when the string does.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, object> StateStamps = new();

    private static long StateStamp(string state) => (long)StateStamps.GetValue(state, static s =>
    {
        var h = new Fnv();
        h.Add(s);
        return (object)h.Value;
    });

    public static long LaneStamp(LiveLane lane, IEnumerable<LiveHit> hits)
    {
        var h = new Fnv();
        h.Add(lane.Id); h.Add(lane.Note); h.Add(lane.NoteSeconds); h.Add(lane.Group); h.Add(lane.Audio); h.Add(lane.Level);
        AddDevice(ref h, lane.Instrument);
        h.Add((long)lane.Devices.Count);
        foreach (var d in lane.Devices) AddDevice(ref h, d);
        AddCurves(ref h, lane.Curves);
        long n = 0;
        foreach (var x in hits)
        {
            n++;
            h.Add(x.Time); h.Add(x.Sample); h.Add(x.Start); h.Add(x.End); h.Add(x.Left); h.Add(x.Right); h.Add(x.Step); h.Add(x.Velocity);
            h.Add(x.Note ?? -1); h.Add(x.NoteSeconds ?? -1); h.Add(x.PostGain);
            h.Add(x.PanL); h.Add(x.PanR); h.Add(x.FadeIn); h.Add(x.FadeOut);
        }
        h.Add(n);
        return h.Value;
    }

    public static long GroupsStamp(LiveArrangement a)
    {
        var h = new Fnv();
        foreach (var g in a.Groups ?? [])
        {
            h.Add(g.Id);
            foreach (var d in g.Devices) AddDevice(ref h, d);
            AddCurves(ref h, g.Curves);
        }
        h.Add("main");
        if (a.Main is { } m) { h.Add(m.Id); foreach (var d in m.Devices) AddDevice(ref h, d); AddCurves(ref h, m.Curves); }
        return h.Value;
    }

    /// <summary>0: there are none.</summary>
    public static long FillStamp(LiveArrangement a)
    {
        if (a.Fill is not { } f) return 0;
        var h = new Fnv();
        foreach (var s in f.Sounds) { h.Add(s.Sample); h.Add((long)s.Start); h.Add((long)s.FadeIn); }
        h.Add(f.Skin ? 1L : 0L); h.Add(f.Level); h.Add(f.UnderSynths);
        h.Add((long)f.Normals.Length); foreach (int l in f.Normals) h.Add((long)l);
        h.Add((long)f.Synths.Length); foreach (int l in f.Synths) h.Add((long)l);
        for (int i = 0; i < f.Times.Length; i++)
        {
            h.Add(f.Times[i]); h.Add((long)f.Which[i]); h.Add((long)f.Lanes[i].Length);
            foreach (int l in f.Lanes[i]) h.Add((long)l);
            foreach (float level in f.Levels[i]) h.Add(level);
        }
        return h.Value == 0 ? 1 : h.Value;
    }

    public static Dictionary<string, long> LaneStamps(LiveArrangement a)
    {
        var byLane = a.Hits.ToLookup(x => x.Lane);
        var stamps = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < a.Lanes.Count; i++) stamps[a.Lanes[i].Id] = LaneStamp(a.Lanes[i], byLane[i]);
        return stamps;
    }

    /// <summary>
    /// The arrangement as a patch on what the host holds, or null to send it whole (nothing to share, another host, or
    /// duplicate lane ids). Song, stems and the beats always go along (they are small).
    /// </summary>
    public static LiveArrangement? MakePatch(LiveArrangement full, Dictionary<string, long> stamps, long groups, Sent? sent, int hostGeneration, long fill = 0)
    {
        if (sent is null || sent.HostGeneration != hostGeneration) return null;
        if (full.Lanes.Select(l => l.Id).Distinct(StringComparer.Ordinal).Count() != full.Lanes.Count) return null;
        var keep = full.Lanes.Where(l => sent.Lanes.TryGetValue(l.Id, out long old) && old == stamps[l.Id]).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        bool keepGroups = sent.Groups == groups, keepFill = fill != 0 && sent.Fill == fill;
        if (keep.Count == 0 && !keepGroups) return null;
        var kept = full.Lanes.Select((l, i) => (l, i)).Where(x => keep.Contains(x.l.Id)).Select(x => x.i).ToHashSet();
        return full with
        {
            Lanes = [.. full.Lanes.Select(l => keep.Contains(l.Id) ? new LiveLane(l.Id, []) : l)],
            Hits = [.. full.Hits.Where(x => !kept.Contains(x.Lane))],
            Groups = keepGroups ? [] : full.Groups,
            Main = keepGroups ? null : full.Main,
            KeepLanes = [.. keep],
            KeepGroups = keepGroups,
            Fill = keepFill ? null : full.Fill,
            KeepFill = keepFill,
            BaseRevision = sent.Revision,
        };
    }

    /// <summary>The host's side: the whole arrangement again from a patch and the one it holds (throws <see cref="NeedFull"/> when it cannot).</summary>
    public static LiveArrangement Resolve(LiveArrangement? held, int heldRevision, LiveArrangement patch)
    {
        if (patch.KeepLanes is null && !patch.KeepGroups && !patch.KeepFill) return patch;
        if (held is null || heldRevision != patch.BaseRevision) throw new InvalidOperationException(NeedFull);
        var keep = (patch.KeepLanes ?? []).ToHashSet(StringComparer.Ordinal);
        var oldIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < held.Lanes.Count; i++) oldIndex[held.Lanes[i].Id] = i;
        var oldHits = held.Hits.ToLookup(x => x.Lane);
        var lanes = new List<LiveLane>(patch.Lanes.Count);
        var hits = new List<LiveHit>(patch.Hits);
        for (int i = 0; i < patch.Lanes.Count; i++)
        {
            var l = patch.Lanes[i];
            if (!keep.Contains(l.Id)) { lanes.Add(l); continue; }
            if (!oldIndex.TryGetValue(l.Id, out int old)) throw new InvalidOperationException(NeedFull);
            lanes.Add(held.Lanes[old]);
            foreach (var x in oldHits[old]) hits.Add(old == i ? x : x with { Lane = i });
        }
        return patch with
        {
            Lanes = lanes, Hits = hits,
            Groups = patch.KeepGroups ? held.Groups : patch.Groups,
            Main = patch.KeepGroups ? held.Main : patch.Main,
            Fill = patch.KeepFill ? held.Fill : patch.Fill,
            KeepLanes = null, KeepGroups = false, KeepFill = false, BaseRevision = 0,
        };
    }
}
