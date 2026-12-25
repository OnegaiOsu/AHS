using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Resources;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>The hitnormals osu! plays by itself, read where a made-up osu! is.</summary>
public sealed class OsuSkinTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-skin-" + Guid.NewGuid().ToString("N"));
    private string Osu => Path.Combine(_root, "osu!");
    private string Keep => Path.Combine(_root, "keep");

    public OsuSkinTests()
    {
        Directory.CreateDirectory(Path.Combine(Osu, "Songs"));
        File.WriteAllText(Path.Combine(Osu, "osu!.exe"), "");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Config(string text, string? user = null) => File.WriteAllText(Path.Combine(Osu, $"osu!.{user ?? Environment.UserName}.cfg"), text);

    private string Sound(string skin, string name)
    {
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(Osu, "Skins", skin)).FullName, name);
        File.WriteAllText(file, name);
        return file;
    }

    /// <summary>The game's file with the default skin in it, as osu! has it: a .NET library whose one resource holds the sounds by name.</summary>
    internal static void Game(string osu, params (string Name, byte[] Data)[] sounds)
    {
        var made = new MemoryStream();
        var writer = new ResourceWriter(made);
        writer.AddResourceData("approachcircle", "System.Drawing.Bitmap, System.Drawing, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a", [0, 1, 0, 0, 0]);
        foreach (var (name, data) in sounds) writer.AddResource(name, data);
        writer.Generate();
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("osu!gameplay.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("osu!gameplay"), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddManifestResource(ManifestResourceAttributes.Public, metadata.GetOrAddString("osu_gameplay.ResourcesStore.resources"), default, 0);
        var resources = new BlobBuilder();
        resources.WriteInt32((int)made.Length);
        resources.WriteBytes(made.ToArray());
        var file = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder(), managedResources: resources).Serialize(file);
        File.WriteAllBytes(Path.Combine(osu, "osu!gameplay.dll"), file.ToArray());
    }

    private static byte[] Some(int seed) { var data = new byte[600]; new Random(seed).NextBytes(data); return data; }

    [Fact]
    public void The_picked_skins_sound_plays_and_the_default_ones_where_it_has_none()
    {
        Game(Osu, ("soft-hitnormal", Some(1)), ("drum-hitnormal", Some(2)), ("soft-hitclap", Some(3)));
        string soft = Sound("My skin", "soft-hitnormal.ogg"), wav = Sound("My skin", "normal-hitnormal.wav");
        Sound("My skin", "normal-hitnormal.mp3");
        Config("LastVersion = b20261217.1\r\nSkinSamples = 1\r\nSkin = My skin\r\nVolumeEffect = 40\r\n");
        Assert.Equal(soft, OsuSkin.Hitnormal(Osu, "soft", Keep));
        Assert.Equal(wav, OsuSkin.Hitnormal(Osu, "normal", Keep));
        string drum = OsuSkin.Hitnormal(Osu, "drum", Keep)!;
        Assert.StartsWith(Keep, drum);
        Assert.Equal(Some(2), File.ReadAllBytes(drum));

        // Another skin picked in osu!, then its sounds switched off there.
        string other = Sound("Other", "drum-hitnormal.wav");
        Config("Skin = Other\r\nSkinSamples = 1\r\n");
        Assert.Equal((other, Some(1)), (OsuSkin.Hitnormal(Osu, "drum", Keep), File.ReadAllBytes(OsuSkin.Hitnormal(Osu, "soft", Keep)!)), new Both());
        Config("Skin = Other\r\nSkinSamples = 0\r\nIgnoreBeatmapSamples = 0\r\n");
        Assert.Equal(drum, OsuSkin.Hitnormal(Osu, "drum", Keep));
        Assert.Null(OsuSkin.Hitnormal(Osu, "normal", Keep));            // not in this game's file
    }

    private sealed class Both : IEqualityComparer<(string? File, byte[] Data)>
    {
        public bool Equals((string? File, byte[] Data) a, (string? File, byte[] Data) b) => a.File == b.File && a.Data.AsSpan().SequenceEqual(b.Data);
        public int GetHashCode((string? File, byte[] Data) x) => x.Data.Length;
    }

    [Fact]
    public void The_default_skins_sound_is_copied_once_and_again_after_osu_is_updated()
    {
        Game(Osu, ("soft-hitnormal", Some(1)));
        string first = OsuSkin.Hitnormal(Osu, "soft", Keep)!;           // no settings of osu!'s at all: its default skin
        var written = File.GetLastWriteTimeUtc(first);
        Assert.Equal(first, OsuSkin.Hitnormal(Osu, "soft", Keep));
        Assert.Equal(written, File.GetLastWriteTimeUtc(first));
        Game(Osu, ("soft-hitnormal", Some(7)));
        File.SetLastWriteTimeUtc(Path.Combine(Osu, "osu!gameplay.dll"), DateTime.UtcNow.AddHours(1));
        Assert.Equal(Some(7), File.ReadAllBytes(OsuSkin.Hitnormal(Osu, "soft", Keep)!));
    }

    [Fact]
    public void A_game_file_that_cannot_be_read_gives_no_sound()
    {
        Assert.Null(OsuSkin.Hitnormal(Osu, "soft", Keep));
        File.WriteAllBytes(Path.Combine(Osu, "osu!gameplay.dll"), Some(1));
        Assert.Null(OsuSkin.Hitnormal(Osu, "soft", Keep));
        Assert.False(Directory.Exists(Keep) && Directory.EnumerateFiles(Keep).Any());
    }

    [Fact]
    public void Osu_is_where_its_songs_are_and_another_users_settings_do_when_there_are_none_of_this_one()
    {
        Assert.Equal(Osu, OsuSkin.FolderOf(Path.Combine(Osu, "Songs") + Path.DirectorySeparatorChar));
        Assert.NotEqual(_root, OsuSkin.FolderOf(Path.Combine(_root, "Maps")));          // no osu! beside them
        string soft = Sound("Theirs", "soft-hitnormal.wav");
        Config("Skin = Theirs\r\n", user: "somebody else");
        Assert.Equal(soft, OsuSkin.Hitnormal(Osu, "soft", Keep));
    }
}
