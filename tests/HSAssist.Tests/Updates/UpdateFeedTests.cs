using System.Net;
using System.Text.Json;
using HSAssist.Core.Updates;

namespace HSAssist.Tests.Updates;

/// <summary>Which release counts as an update, and what is refused.</summary>
public sealed class UpdateFeedTests
{
    private const string Hash = "570e7f52034f27893865eff0785cc6d6878ff64b6b05dd3558e5d2770a5972a5";
    private static AppVersion V(string s) => AppVersion.TryParse(s) ?? throw new ArgumentException(s);

    private static object Asset(string name = "AHS-0.1.0-alpha.4-setup.exe", string? url = null, string state = "uploaded", string? digest = "sha256:" + Hash, long size = 5) =>
        new { name, state, size, digest, browser_download_url = url ?? UpdateFeed.GitHubDownloads + "v/" + name };

    private static object Release(string tag, bool pre = true, bool draft = false, params object[] assets) =>
        new { tag_name = tag, name = "AHS " + tag, body = "notes", html_url = UpdateFeed.ReleasesPage + "/tag/" + tag, draft, prerelease = pre, assets = assets.Length == 0 ? [Asset()] : assets };

    private static AppUpdate? Pick(string current, params object[] releases) => UpdateFeed.Pick(JsonSerializer.Serialize(releases), V(current), UpdateFeed.GitHubDownloads);

    [Theory]
    [InlineData("0.1.0-alpha", "0.1.0-alpha.1")]
    [InlineData("0.1.0-alpha.2", "v0.1.0-alpha.3")]
    [InlineData("0.1.0-alpha.9", "0.1.0-alpha.10")]
    [InlineData("0.1.0-alpha.10", "0.1.0-beta.1")]
    [InlineData("0.1.0-beta.1", "0.1.0")]
    [InlineData("0.1.0", "0.1.1-alpha.1")]
    [InlineData("0.9.0", "0.10.0")]
    public void Versions_are_in_order(string older, string newer)
    {
        Assert.True(V(older).CompareTo(V(newer)) < 0);
        Assert.True(V(newer).CompareTo(V(older)) > 0);
    }

    [Fact]
    public void The_commit_after_a_plus_does_not_count() => Assert.Equal(0, V("0.1.0-alpha.3+b1ac14e").CompareTo(V("v0.1.0-alpha.3")));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("0.1")]
    [InlineData("0.1.0-..\\x")]
    [InlineData("0.1.0-a/b")]
    public void What_is_no_version_is_refused(string text) => Assert.Null(AppVersion.TryParse(text));

    [Fact]
    public void The_newest_release_is_picked_whatever_the_order()
    {
        var u = Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.4"), Release("v0.1.0-alpha.11"), Release("v0.1.0-alpha.5"), Release("v0.1.0-alpha.2"));
        Assert.Equal("0.1.0-alpha.11", u!.Version.ToString());
        Assert.Equal((5, Hash, "notes"), (u.Size, u.Sha256, u.Notes));
    }

    [Fact]
    public void The_same_or_an_older_release_is_no_update() => Assert.Null(Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.3"), Release("v0.1.0-alpha.2")));

    [Fact]
    public void Pre_releases_are_for_pre_releases()
    {
        Assert.Null(Pick("0.1.0", Release("v0.2.0-alpha.1"), Release("v0.2.0", pre: true)));
        Assert.Equal("0.2.0", Pick("0.1.0", Release("v0.2.0", pre: false))!.Version.ToString());
        Assert.Equal("0.1.0", Pick("0.1.0-alpha.3", Release("v0.1.0", pre: false))!.Version.ToString());
    }

    [Fact]
    public void A_release_without_a_usable_installer_is_passed_over()
    {
        object[] bad =
        [
            Asset(digest: null), Asset(digest: "sha256:zz"), Asset(state: "starter"), Asset(size: 0), Asset(name: "notes.txt"), Asset(name: @"AHS-..\x-setup.exe"),
            Asset(url: "https://example.com/AHS-0.1.0-alpha.4-setup.exe"), Asset(url: "https://github.com/Other/AHS/releases/download/v/AHS-0.1.0-alpha.4-setup.exe"),
        ];
        foreach (var asset in bad) Assert.Null(Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: asset)));
        Assert.Null(Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.4", draft: true)));
        Assert.Equal("0.1.0-alpha.4", Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.5", assets: Asset(state: "starter")), Release("v0.1.0-alpha.4"))!.Version.ToString());
    }

    private sealed class Answer(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(answer());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "[]")]
    [InlineData(HttpStatusCode.NotFound, "[]")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task A_failed_check_says_so(HttpStatusCode code, string body)
    {
        var feed = new UpdateFeed(new HttpClient(new Answer(() => new(code) { Content = new StringContent(body) })));
        await Assert.ThrowsAsync<UpdateCheckException>(() => feed.NewerAsync(V("0.1.0-alpha.3")));
    }

    [Fact]
    public async Task No_connection_says_so()
    {
        var feed = new UpdateFeed(new HttpClient(new Answer(() => throw new HttpRequestException("no such host"))));
        await Assert.ThrowsAsync<UpdateCheckException>(() => feed.NewerAsync(V("0.1.0-alpha.3")));
    }

    [Fact]
    public void Used_installers_are_removed_and_nothing_else()
    {
        string folder = Directory.CreateTempSubdirectory("ahs-updates-").FullName;
        try
        {
            foreach (string v in new[] { "0.1.0-alpha.3", "0.1.0-alpha.4", "0.1.0-alpha.5", "mine" })
            {
                Directory.CreateDirectory(Path.Combine(folder, v));
                File.WriteAllText(Path.Combine(folder, v, $"AHS-{v}-setup.exe"), "x");
            }
            File.WriteAllText(Path.Combine(folder, "0.1.0-alpha.4", "own.txt"), "x");
            UpdateFolder.Clean(folder, V("0.1.0-alpha.4"));
            Assert.False(Directory.Exists(Path.Combine(folder, "0.1.0-alpha.3")));
            Assert.True(File.Exists(Path.Combine(folder, "0.1.0-alpha.4", "own.txt")));
            Assert.True(File.Exists(Path.Combine(folder, "0.1.0-alpha.5", "AHS-0.1.0-alpha.5-setup.exe")));
            Assert.True(File.Exists(Path.Combine(folder, "mine", "AHS-mine-setup.exe")));
            UpdateFolder.Clean(folder, V("0.1.0-alpha.4"), keep: V("0.1.0-alpha.6"));
            Assert.False(Directory.Exists(Path.Combine(folder, "0.1.0-alpha.5")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
