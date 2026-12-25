namespace HSAssist.Server;

/// <summary>
/// What a duplicated track takes along from the files beside refine.json: its devices (chains.json),
/// its automation and pan (automation.json), its sample trim (clips.json), its place in a group, and the
/// osu! sample set and sound chosen for it (osu/settings.json).
/// Works for sample lanes and MIDI tracks ("midi:m1") alike.
/// </summary>
public static class LaneCopy
{
    public static void Copy(ProjectSession p, string from, string to)
    {
        lock (ChainEndpoints.Gate)
        {
            var chains = ChainEndpoints.Load(p);
            if (chains.Lanes.TryGetValue(from, out var chain)) { chains.Lanes[to] = chain; chains.Save(ChainEndpoints.PathOf(p)); }
        }

        AutomationEndpoints.Change(p, automation =>
        {
            bool changed = false;
            if (automation.Lanes.TryGetValue(from, out var curves)) { automation.Lanes[to] = new(curves); changed = true; }
            if (automation.Devices.TryGetValue(from, out var devices)) { automation.Devices[to] = new(devices, StringComparer.OrdinalIgnoreCase); changed = true; }
            if (automation.Pans.TryGetValue(from, out double pan)) { automation.Pans[to] = pan; changed = true; }
            return changed;
        });

        var trims = ClipEndpoints.Load(p);
        if (trims.TryGetValue(from, out var trim)) ClipEndpoints.Save(p, to, trim);

        var groups = TrackGroups.Load(p);
        if (TrackGroups.Of(groups, from) is { } group) TrackGroups.Save(p, TrackGroups.Add(groups, to, group.Id));

        var export = OsuEndpoints.SettingsOf(p);
        var next = export;
        if (export.Slots.TryGetValue(from, out var slot)) next = next with { Slots = new(export.Slots) { [to] = slot } };
        if (export.Limits.TryGetValue(from, out double limit)) next = next with { Limits = new(export.Limits) { [to] = limit } };
        if (next != export) OsuEndpoints.SetSettings(p, next);
    }
}
