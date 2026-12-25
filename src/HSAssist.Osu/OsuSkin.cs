using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using HSAssist.Core.IO;

namespace HSAssist.Osu;

/// <summary>
/// The hitnormals of the skin the player uses in osu!, which ring under every hit whose mapset has none. They are read where osu! is
/// installed; the default skin's are inside one of the game's files.
/// </summary>
public static class OsuSkin
{
    private sealed record Choice(string Skin, bool Samples);

    private static readonly FileCache<Choice> Configs = new(Read);
    private static readonly ConcurrentDictionary<string, string?> Defaults = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The order osu! looks for a sound's file in.</summary>
    private static readonly string[] Formats = [".wav", ".ogg", ".mp3"];

    /// <summary>The folder osu! is in: the one its Songs folder is in, or the usual one. Null when it is in neither.</summary>
    public static string? FolderOf(string? songs)
    {
        string? around = songs is null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(songs));
        string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!");
        return new[] { around, usual }.FirstOrDefault(folder => folder is not null && File.Exists(Path.Combine(folder, "osu!.exe")));
    }

    /// <summary>The file of a sample set's hitnormal, null when there is none.</summary>
    /// <param name="osu">The folder osu! is in.</param>
    /// <param name="set">The sample set as files are named: normal, soft or drum.</param>
    /// <param name="keep">The folder the default skin's sounds are copied to, to be played from.</param>
    public static string? Hitnormal(string osu, string set, string keep)
    {
        string name = $"{set}-hitnormal";
        if (ChoiceIn(osu) is { Samples: true, Skin.Length: > 0 } own)
        {
            string folder = Path.Combine(osu, "Skins", own.Skin);
            if (Formats.Select(ending => Path.Combine(folder, name + ending)).FirstOrDefault(File.Exists) is { } file) return file;
        }
        string dll = Path.Combine(osu, "osu!gameplay.dll");
        if (!File.Exists(dll)) return null;
        string copy = Path.Combine(keep, $"{name}-{File.GetLastWriteTimeUtc(dll).Ticks:x}.wav");
        if (File.Exists(copy)) return copy;
        return Defaults.GetOrAdd(copy, _ => Extract(dll, name, copy)) is { } made && File.Exists(made) ? made : null;
    }

    private static Choice ChoiceIn(string osu)
    {
        try
        {
            string config = Path.Combine(osu, $"osu!.{Environment.UserName}.cfg");
            if (!File.Exists(config)) config = Directory.EnumerateFiles(osu, "osu!.*.cfg").MaxBy(File.GetLastWriteTimeUtc) ?? config;
            if (File.Exists(config)) return Configs.Get(config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new("", false);
    }

    /// <summary>Which skin is on, and whether its sounds are. Nothing else of the file is kept: the player's login is in it too.</summary>
    private static Choice Read(string config)
    {
        string skin = "";
        bool samples = true;
        using var lines = new StreamReader(new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (lines.ReadLine() is { } line)
        {
            if (!line.StartsWith("Skin", StringComparison.Ordinal) || line.Split('=', 2) is not [var key, var value]) continue;
            if (key.Trim() == "Skin") skin = value.Trim();
            else if (key.Trim() == "SkinSamples") samples = value.Trim() != "0";
        }
        return new(skin, samples);
    }

    private static bool Holds(ResourceReader all, string name)
    {
        // The names only: most of what is in there are pictures of a kind that cannot be read here.
        for (var each = all.GetEnumerator(); each.MoveNext();) if ((string)each.Key == name) return true;
        return false;
    }

    /// <summary>Copies one of the default skin's sounds out of the game's file; null when it is not in it.</summary>
    private static string? Extract(string dll, string name, string copy)
    {
        try
        {
            using var file = new PEReader(File.OpenRead(dll));
            var metadata = file.GetMetadataReader();
            var all = file.GetSectionData(file.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
            foreach (var handle in metadata.ManifestResources)
            {
                var resource = metadata.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || !metadata.GetString(resource.Name).EndsWith(".resources", StringComparison.Ordinal)) continue;
                var bytes = all.GetReader((int)resource.Offset, all.Length - (int)resource.Offset);
                using var sounds = new ResourceReader(new MemoryStream(bytes.ReadBytes(bytes.ReadInt32())));
                if (!Holds(sounds, name)) continue;
                sounds.GetResourceData(name, out string type, out byte[] data);
                if (type != "ResourceTypeCode.ByteArray" || data.Length < 48) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                AtomicFile.Write(copy, temp => File.WriteAllBytes(temp, data[4..]));            // its length comes first
                return copy;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException or NotSupportedException or InvalidOperationException) { }
        return null;
    }
}
