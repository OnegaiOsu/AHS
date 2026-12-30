using System.Runtime.CompilerServices;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>osu! is found where Windows opens beatmaps with it, and its songs where its settings say.</summary>
[Collection(nameof(OsuInstallTests))]
public sealed class OsuInstallTests : IDisposable
{
    /// <summary>The tests never look at the osu! of this computer.</summary>
    [ModuleInitializer]
    internal static void None() => OsuInstall.OpensBeatmaps = () => [];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-osu-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        None();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Folder(string path) => Directory.CreateDirectory(Path.Combine(_root, path)).FullName;
    private string Program(string folder) { string file = Path.Combine(Folder(folder), "osu!.exe"); File.WriteAllText(file, ""); return file; }

    [Fact]
    public void The_songs_folder_is_the_one_the_settings_name_or_the_one_beside_the_program()
    {
        string osu = Folder("osu!"), config = Path.Combine(osu, $"osu!.{Environment.UserName}.cfg");
        Assert.Null(OsuInstall.SongsIn(osu));
        string songs = Folder("osu!/Songs"), maps = Folder("osu!/Maps"), far = Folder("far/Beatmaps");
        Assert.Equal(songs, OsuInstall.SongsIn(osu));
        foreach (var (written, there) in new[] { ("Maps", maps), (far, far), ("Songs", songs), ("Gone", songs), ("", songs), (@"Q:\none", songs) })
        {
            File.WriteAllText(config, $"# osu! configuration\r\nUsername = someone\r\nBeatmapDirectory = {written}\r\nBeatmapDirectoryOther = x\r\nSkin = mine\r\n");
            Assert.Equal(there, OsuInstall.SongsIn(osu));
        }
        Assert.Null(OsuInstall.SongsIn(Path.Combine(_root, "nowhere")));
    }

    [Fact]
    public void It_is_the_program_that_opens_beatmaps_and_has_a_songs_folder()
    {
        // osu!(lazer) opens them too, and has none.
        string lazer = Program("osulazer/current"), osu = Program("Games/osu! stable"), plain = Program("plain");
        string songs = Folder("Games/osu! stable/Songs"), other = Folder("plain/Songs");
        OsuInstall.OpensBeatmaps = () => [$"\"{lazer}\" \"%1\"", $"\"{osu}\" \"%1\"", $"{plain} %1"];
        Assert.Equal(songs, OsuInstall.SongsFolder());
        OsuInstall.OpensBeatmaps = () => ["", "\"", "notepad.exe %1", "\"C:\\Windows\\notepad.exe\" \"%1\"", $"{plain} %1"];
        Assert.Equal(other, OsuInstall.SongsFolder());

        // Songs kept somewhere else: the skins are where the program is.
        OsuInstall.OpensBeatmaps = () => [$"\"{osu}\" \"%1\""];
        Assert.Equal(Path.GetDirectoryName(osu), OsuSkin.FolderOf(Folder("far/Beatmaps")));
        Assert.Equal(Path.GetDirectoryName(plain), OsuSkin.FolderOf(other));
    }
}
