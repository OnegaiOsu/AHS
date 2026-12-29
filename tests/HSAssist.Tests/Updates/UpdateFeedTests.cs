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

    private static AppUpdate? Pick(string current, params object[] releases) => PickWith(null, current, releases);
    private static AppUpdate? PickWith(string? models, string current, params object[] releases) => UpdateFeed.Pick(JsonSerializer.Serialize(releases), V(current), UpdateFeed.GitHubDownloads, models);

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

    [Fact]
    public void The_small_installer_is_for_a_copy_with_the_same_models()
    {
        object release = Release("v0.1.0-alpha.4", assets: [Asset("AHS-0.1.0-alpha.4-update-0a1b2c3d.exe", size: 2), Asset()]);
        Assert.Equal(("AHS-0.1.0-alpha.4-update-0a1b2c3d.exe", 2), (PickWith("0a1b2c3d", "0.1.0-alpha.3", release)!.FileName, PickWith("0a1b2c3d", "0.1.0-alpha.3", release)!.Size));
        // Other models, none at all, or a small one that cannot be used: the whole one.
        Assert.All((string?[])["99999999", null], models => Assert.Equal("AHS-0.1.0-alpha.4-setup.exe", PickWith(models, "0.1.0-alpha.3", release)!.FileName));
        Assert.Equal("AHS-0.1.0-alpha.4-setup.exe", PickWith("0a1b2c3d", "0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: [Asset("AHS-0.1.0-alpha.4-update-0a1b2c3d.exe", digest: null), Asset()]))!.FileName);
        // Of another version it is not this release's.
        Assert.Equal("AHS-0.1.0-alpha.4-setup.exe", PickWith("0a1b2c3d", "0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: [Asset("AHS-0.1.0-alpha.5-update-0a1b2c3d.exe"), Asset()]))!.FileName);
        // Alone it is an update only for those it fits. A copy from before there was one never takes it for the whole one, by its name.
        object alone = Release("v0.1.0-alpha.4", assets: Asset("AHS-0.1.0-alpha.4-update-0a1b2c3d.exe"));
        Assert.NotNull(PickWith("0a1b2c3d", "0.1.0-alpha.3", alone));
        Assert.Null(Pick("0.1.0-alpha.3", alone));
        Assert.DoesNotMatch(@"^AHS-[0-9A-Za-z.\-]{1,60}-setup\.exe$", UpdateFeed.SmallName(V("0.1.0-alpha.4"), "0a1b2c3d"));
    }

    [Fact]
    public void The_mark_says_which_models_are_there()
    {
        string folder = Directory.CreateTempSubdirectory("ahs-models-").FullName;
        try
        {
            Assert.Null(ModelMark.Of(Path.Combine(folder, "none")));
            Assert.Null(ModelMark.Of(folder));
            Directory.CreateDirectory(Path.Combine(folder, "B_model"));
            Directory.CreateDirectory(Path.Combine(folder, "a_model"));
            File.WriteAllText(Path.Combine(folder, "a_model", "net.onnx"), "12345");
            File.WriteAllText(Path.Combine(folder, "B_model", "config.json"), "{}");
            File.WriteAllText(Path.Combine(folder, "B_model", "z.bin"), "");
            Assert.Equal("f41932da", ModelMark.Of(folder));                // SHA-256 of "a_model/net.onnx|5", "b_model/config.json|2", "b_model/z.bin|0"
            File.AppendAllText(Path.Combine(folder, "a_model", "net.onnx"), "6");
            Assert.NotEqual("f41932da", ModelMark.Of(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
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
    public void The_signature_is_the_one_beside_the_installer_that_is_picked()
    {
        const string Whole = "AHS-0.1.0-alpha.4-setup.exe", Small = "AHS-0.1.0-alpha.4-update-0a1b2c3d.exe";
        object release = Release("v0.1.0-alpha.4", assets: [Asset(Small), Asset(Small + ".sig", size: 89), Asset(Whole), Asset(Whole + ".sig", size: 89, digest: null)]);
        Assert.Equal(UpdateFeed.GitHubDownloads + "v/" + Whole + ".sig", Pick("0.1.0-alpha.3", release)!.SignatureUrl);
        Assert.Equal(UpdateFeed.GitHubDownloads + "v/" + Small + ".sig", PickWith("0a1b2c3d", "0.1.0-alpha.3", release)!.SignatureUrl);
        // A signature is never taken for an installer, wherever it stands in the list, nor alone.
        object first = Release("v0.1.0-alpha.4", assets: [Asset(Whole + ".sig"), Asset(Small + ".sig"), Asset(Whole), Asset(Small)]);
        Assert.Equal((Whole, Small), (Pick("0.1.0-alpha.3", first)!.FileName, PickWith("0a1b2c3d", "0.1.0-alpha.3", first)!.FileName));
        Assert.Null(PickWith("0a1b2c3d", "0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: [Asset(Whole + ".sig"), Asset(Small + ".sig")])));
        // None, that of another file, one from elsewhere, one that is not there yet, or something else by its size: the update has none.
        foreach (object[] others in new object[][] { [], [Asset(Small + ".sig")], [Asset(Whole + ".sig", url: "https://example.com/" + Whole + ".sig")], [Asset(Whole + ".sig", state: "starter")], [Asset(Whole + ".sig", size: 5000)] })
        {
            var update = Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: [Asset(Whole), .. others]));
            Assert.Null(update!.SignatureUrl);
        }
    }

    [Fact]
    public async Task A_signature_is_read_only_as_far_as_one_can_be()
    {
        var update = Pick("0.1.0-alpha.3", Release("v0.1.0-alpha.4", assets: [Asset(), Asset("AHS-0.1.0-alpha.4-setup.exe.sig")]))!;
        UpdateFeed Answers(HttpStatusCode code, string body) => new(new HttpClient(new Answer(() => new(code) { Content = new StringContent(body) })));
        Assert.Equal("c2ln\n", await Answers(HttpStatusCode.OK, "c2ln\n").SignatureAsync(update));
        Assert.Equal(UpdateSignature.MostBytes, (await Answers(HttpStatusCode.OK, new string('x', 100_000)).SignatureAsync(update))!.Length);
        Assert.Null(await Answers(HttpStatusCode.OK, "c2ln").SignatureAsync(update with { SignatureUrl = null }));
        await Assert.ThrowsAsync<UpdateCheckException>(() => Answers(HttpStatusCode.NotFound, "").SignatureAsync(update));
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
                if (v != "mine") File.WriteAllText(Path.Combine(folder, v, $"AHS-{v}-update-0a1b2c3d.exe.part"), "x");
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
