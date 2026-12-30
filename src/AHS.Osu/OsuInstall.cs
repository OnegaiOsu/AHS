using HSAssist.Core.IO;
using Microsoft.Win32;

namespace HSAssist.Osu;

/// <summary>Where osu! is on this computer, and the few of its settings that say what it plays from where.</summary>
public static class OsuInstall
{
    /// <summary>What is read of osu!'s settings. Nothing else of the file is kept: the player's login is in it too.</summary>
    /// <param name="Skin">The skin that is on.</param>
    /// <param name="SkinSamples">Whether its sounds play.</param>
    /// <param name="Songs">The Songs folder as it is written there, from osu!'s own folder.</param>
    internal sealed record Settings(string Skin, bool SkinSamples, string Songs);

    private static readonly FileCache<Settings> Configs = new(Read);

    /// <summary>What Windows opens beatmaps with, the command lines. osu!(lazer) can be among them; it has no Songs folder. (The tests say it is nothing.)</summary>
    internal static Func<IEnumerable<string>> OpensBeatmaps { get; set; } = () =>
        new[] { "osustable.File.osz", "osustable.Uri.osu", "osu!", "osu" }.Select(name =>
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"{name}\shell\open\command");
                return key?.GetValue(null) as string;
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
        }).OfType<string>();

    /// <summary>The folders osu! may be in: the one Windows opens beatmaps with, then the usual one.</summary>
    internal static IEnumerable<string> Folders() =>
        OpensBeatmaps().Select(command => command.StartsWith('"') ? command.Split('"')[1] : command[..(command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is var at and >= 0 ? at + 4 : 0)])
            .Where(program => Path.IsPathFullyQualified(program) && Path.GetFileName(program).Equals("osu!.exe", StringComparison.OrdinalIgnoreCase))
            .Select(program => Path.GetDirectoryName(program)!)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!"));

    /// <summary>The Songs folder of the osu! that is installed, null when there is none.</summary>
    public static string? SongsFolder() => Folders().Select(SongsIn).FirstOrDefault(songs => songs is not null);

    /// <summary>An osu!'s Songs folder: the one its settings name, else the one beside the program.</summary>
    internal static string? SongsIn(string osu)
    {
        try { return new[] { SettingsIn(osu).Songs, "Songs" }.Where(s => s.Length > 0).Select(s => Path.GetFullPath(s, osu)).FirstOrDefault(Directory.Exists); }
        catch (ArgumentException) { return null; }
    }

    internal static Settings SettingsIn(string osu)
    {
        try
        {
            string config = Path.Combine(osu, $"osu!.{Environment.UserName}.cfg");
            if (!File.Exists(config) && Directory.Exists(osu)) config = Directory.EnumerateFiles(osu, "osu!.*.cfg").MaxBy(File.GetLastWriteTimeUtc) ?? config;
            if (File.Exists(config)) return Configs.Get(config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new("", false, "");
    }

    private static Settings Read(string config)
    {
        var read = new Settings("", true, "");
        using var lines = new StreamReader(new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (lines.ReadLine() is { } line)
        {
            if (!line.StartsWith("Skin", StringComparison.Ordinal) && !line.StartsWith("BeatmapDirectory", StringComparison.Ordinal) || line.Split('=', 2) is not [var key, var value]) continue;
            read = key.Trim() switch
            {
                "Skin" => read with { Skin = value.Trim() },
                "SkinSamples" => read with { SkinSamples = value.Trim() != "0" },
                "BeatmapDirectory" => read with { Songs = value.Trim() },
                _ => read,
            };
        }
        return read;
    }
}
