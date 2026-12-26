using HSAssist.Core.IO;

namespace HSAssist.Tests;

/// <summary>Which paths out of a project's files the disk is asked about.</summary>
public sealed class PathRuleTests
{
    private const string Project = @"C:\Users\me\Documents\HSAssist\Projects\Song";
    private static bool Allows(string? path, string project = Project, params string[] user) => PathRule.Allows(path, project, () => user);

    [Theory]
    [InlineData(@"C:\music\song.mp3")]
    [InlineData(@"c:/music/song.mp3")]
    [InlineData(@"Z:\on a share\song.mp3")]             // a drive's letter is the user's own
    [InlineData(@"C:\music\\song.mp3")]
    [InlineData(@"\\?\C:\a very long path\song.mp3")]
    [InlineData(@"\music\song.mp3")]
    [InlineData("/home/me/song.mp3")]
    [InlineData(@"samples\kick.wav")]
    [InlineData("kick.wav")]
    [InlineData(@"C:\music\console.wav")]
    [InlineData(@"C:\music\com10.wav")]
    public void One_on_this_computer_is(string path) => Assert.True(Allows(path));

    [Theory]
    [InlineData(@"\\server\share\song.mp3")]
    [InlineData("//server/share/song.mp3")]
    [InlineData(@"\/server\share/song.mp3")]
    [InlineData(@"/\server/share\song.mp3")]
    [InlineData(@"  \\server\share\song.mp3")]
    [InlineData(@"\\\server\share\song.mp3")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"\\server@SSL\DavWWWRoot\song.mp3")]
    [InlineData(@"\\192.168.0.7\share\song.mp3")]
    [InlineData(@"\\?\UNC\server\share\song.mp3")]
    [InlineData(@"\\?\unc\server\share\song.mp3")]
    [InlineData("//?/UNC/server/share/song.mp3")]
    [InlineData(@"\\.\UNC\server\share\song.mp3")]
    [InlineData(@"\??\UNC\server\share\song.mp3")]
    [InlineData(@"\\?\\UNC\server\share\song.mp3")]
    [InlineData(@"\\?\GLOBALROOT\Device\Mup\server\share\song.mp3")]
    [InlineData(@"\\.\C:\music\song.mp3")]
    [InlineData(@"\\.\pipe\song")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\Volume{26a21bda-a627-11d7-9931-806e6f6e6963}\song.mp3")]
    [InlineData("file://server/share/song.mp3")]
    [InlineData("file:///C:/music/song.mp3")]
    [InlineData("http://server/song.mp3")]
    [InlineData(@"C:\music\song.mp3:stream")]
    [InlineData("NUL")]
    [InlineData(@"C:\music\con.wav")]
    [InlineData(@"C:\music\COM1 .wav")]
    [InlineData(@"\\server\share\LPT1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("C:\\mu\0sic\\song.mp3")]
    public void One_that_leads_elsewhere_is_not(string? path) => Assert.False(Allows(path));

    /// <summary>The user has a folder of their own there, or the project itself is there: on that share, and on no other.</summary>
    [Theory]
    [InlineData(@"\\nas\music\hits\kick.wav", true)]
    [InlineData("//NAS/Music/kick.wav", true)]
    [InlineData(@"\\?\UNC\nas\music\kick.wav", true)]
    [InlineData(@"\\nas\music\..\..\other\kick.wav", true)]         // Windows does not go above a share
    [InlineData(@"\\nas\other\kick.wav", false)]
    [InlineData(@"\\nas2\music\kick.wav", false)]
    [InlineData(@"\\nas\music2\kick.wav", false)]
    [InlineData(@"\\nas.\music\kick.wav", false)]
    [InlineData(@"\\nas@80\music\kick.wav", false)]
    [InlineData(@"\\.\nas\music\kick.wav", false)]
    [InlineData(@"\\nas\music\con.wav", false)]
    public void One_on_a_share_is_where_the_user_has_a_folder(string path, bool allowed)
    {
        Assert.Equal(allowed, Allows(path, Project, @"D:\samples", @"\\nas\music\samples\"));
        Assert.Equal(allowed, Allows(path, @"\\nas\music\projects\Song"));
        Assert.Equal(allowed, Allows(path, @"\\?\UNC\nas\music\projects\Song"));
        Assert.False(Allows(path));
    }

    /// <summary>Whole shares are compared: a folder that only says a computer's name opens none of its shares.</summary>
    [Fact]
    public void A_folder_that_is_no_share_opens_none() => Assert.False(Allows(@"\\nas\music\kick.wav", Project, @"\\nas", @"\\", "", @"\\?\"));

    [Theory]
    [InlineData(@"\\server\share\the song.mp3", "the song.mp3")]
    [InlineData("//server/share/the song.mp3", "the song.mp3")]
    [InlineData("file://server/share/song.mp3", "song.mp3")]
    [InlineData(@"\\server\share\", "share")]
    [InlineData(@"C:\music\song.mp3:stream", "stream")]
    [InlineData(@"\\server\share\so?ng.mp3", "so_ng.mp3")]
    [InlineData(@"\\.\pipe\NUL", "_NUL")]
    [InlineData(@"\\server\share\..", "_")]
    [InlineData("", "_")]
    public void One_that_is_not_stands_for_a_file_of_its_name_in_the_project(string path, string name)
    {
        Assert.Equal(name, PathRule.NameOf(path));
        Assert.Equal(path.Length == 0 ? "" : Path.Combine(Project, name), PathRule.Look(path, Project));
        Assert.Equal(@"C:\music\song.mp3", PathRule.Look(@"C:\music\song.mp3", Project));
    }

    /// <summary>Windows asks the disk for the long name when a path with a ~ is written out in full.</summary>
    [Fact]
    public void Only_one_the_disk_may_be_asked_about_is_written_out_in_full()
    {
        Assert.Equal(@"\\server\share\SONGS~1\..\x", PathRule.Full(@"\\server\share\SONGS~1\..\x", Project));
        string here = Path.Combine(Path.GetTempPath(), "a", "..", "b");
        Assert.Equal(Path.GetFullPath(here), PathRule.Full(here, Project));
    }

    [Fact]
    public void A_name_stays_a_name()
    {
        foreach (string name in new[] { "9f86d081884c7d659a2feaa0c55ad015", "test", "m1.v2.wav", "kick (2).wav", ".hidden" }) Assert.Equal(name, PathRule.NameOf(name));
    }
}
