using HSAssist.Osu;

namespace HSAssist.Server.Playback;

/// <summary>What osu! plays by itself where none of the project's sounds is a hitnormal: the one of the player's skin, of the sample set the map is on there.</summary>
internal static class SkinHitnormals
{
    /// <summary>Its file by the time in the song (null: that set has none). Null when osu! is not on this computer.</summary>
    public static Func<double, string?>? Of(ProjectSession p, OsuEndpoints.OsuSettings settings)
    {
        if (OsuSkin.FolderOf(OsuEndpoints.SongsFolder(p, settings)) is not { } osu) return null;
        var sets = OsuEndpoints.BaseMapOf(settings) is { } map && File.Exists(map) ? MapSampleSets.Of(map) : null;
        var files = new Dictionary<string, string?>();
        return time =>
        {
            string set = sets?.NameAt(Math.Round(OsuEndpoints.Ms(p, time), MidpointRounding.AwayFromZero)) ?? "normal";
            return files.TryGetValue(set, out string? known) ? known : files[set] = OsuSkin.Hitnormal(osu, set, Path.Combine(AppSettings.Folder, "osu-skin"));
        };
    }
}
