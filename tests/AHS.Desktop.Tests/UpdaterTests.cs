using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using AHS.Core.Updates;

namespace AHS.Desktop.Tests;

/// <summary>The app's side of an update.</summary>
public sealed class UpdaterTests : IDisposable
{
    private const string Newer = "9.9.9-alpha", Setup = $"AHS-{Newer}-setup.exe";
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256), _spare = ECDsa.Create(ECCurve.NamedCurves.nistP256), _stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly HttpListener _site = new();
    private readonly string _url;
    /// <summary>What the release has, by name; what was asked for, in order; and which installers were started.</summary>
    private readonly Dictionary<string, byte[]> _files = new() { [Setup] = RandomNumberGenerator.GetBytes(300_000) };
    private readonly List<string> _asked = [], _started = [];

    public UpdaterTests()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        _url = $"http://127.0.0.1:{port}/";
        _site.Prefixes.Add(_url);
        _site.Start();
        _ = Task.Run(async () =>
        {
            while (_site.IsListening)
                try
                {
                    var to = await _site.GetContextAsync();
                    string name = to.Request.Url!.AbsolutePath[1..];
                    lock (_asked) _asked.Add(name);
                    byte[]? answer = name == "releases.json" ? Encoding.UTF8.GetBytes(Release()) : _files.GetValueOrDefault(name);
                    if (answer is null) to.Response.StatusCode = 404; else to.Response.ContentLength64 = answer.Length;
                    to.Response.OutputStream.Write(answer);
                    to.Response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException) { }
        });
        if (Directory.Exists(Updater.Folder)) Directory.Delete(Updater.Folder, recursive: true);
    }

    public void Dispose()
    {
        _site.Close();
        foreach (var key in new[] { _key, _spare, _stranger }) key.Dispose();
    }

    private string Release() => JsonSerializer.Serialize(new[] { new
    {
        tag_name = "v" + Newer, name = "AHS " + Newer, body = "What is new", html_url = UpdateFeed.ReleasesPage, draft = false, prerelease = true,
        assets = _files.Select(f => new { name = f.Key, state = "uploaded", size = f.Value.Length, digest = "sha256:" + Sha(f.Value), browser_download_url = _url + f.Key }).ToArray(),
    } });

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    private static string Open(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    private byte[] Signature(ECDsa key, string version = Newer, string name = Setup, byte[]? of = null) =>
        Encoding.ASCII.GetBytes(Convert.ToBase64String(key.SignData(UpdateSignature.Text(AppVersion.TryParse(version)!, name, (of ?? _files[Setup]).Length, Sha(of ?? _files[Setup])), HashAlgorithmName.SHA256)) + "\n");

    private Updater With(params ECDsa[] keys) => new(null)
    {
        Keys = [.. keys.Select(Open)], Releases = () => new UpdateFeed(releases: _url + "releases.json", downloads: _url), Open = start => _started.Add(start.FileName), OthersOpen = () => false,
    };

    /// <summary>Check, download and install, one after the other, as far as it goes.</summary>
    private static async Task Through(Updater updater, Action<string>? beforeInstall = null)
    {
        await updater.CheckAsync();
        Assert.Equal(Updater.Step.Available, updater.State);
        string setup = updater.Update!.PathIn(Updater.Folder);
        await updater.DownloadAsync();
        beforeInstall?.Invoke(setup);
        await updater.InstallAsync();
    }

    [Fact]
    public async Task Without_a_key_an_update_needs_no_signature_and_none_is_asked_for()
    {
        _files[Setup + ".sig"] = Encoding.ASCII.GetBytes("not one");
        var updater = With();
        await Through(updater);
        Assert.Null(updater.Error);
        Assert.Single(_started);
        Assert.Equal(["releases.json", Setup], _asked);
    }

    [Fact]
    public async Task With_a_key_an_update_signed_with_it_or_the_spare_one_is_started()
    {
        foreach (var signer in new[] { _key, _spare })
        {
            _asked.Clear();
            _started.Clear();
            _files[Setup + ".sig"] = Signature(signer);
            var updater = With(_key, _spare);
            await Through(updater);
            Assert.Null(updater.Error);
            Assert.EndsWith(Setup, Assert.Single(_started));
            // The signature first: a wrong one costs no download.
            Assert.Equal(["releases.json", Setup + ".sig"], _asked.Take(2));
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("no signature")]
    [InlineData("a stranger's")]
    [InlineData("of another version")]
    [InlineData("of another name")]
    [InlineData("of another file")]
    public async Task Any_other_update_is_neither_downloaded_nor_started(string signature)
    {
        byte[]? there = signature switch
        {
            "no signature" => Encoding.ASCII.GetBytes("<html>"),
            "a stranger's" => Signature(_stranger),
            // An older installer under a new release's name, or put there as another file of it.
            "of another version" => Signature(_key, version: "0.2.4-alpha"),
            "of another name" => Signature(_key, name: "AHS-0.2.4-alpha-setup.exe"),
            "of another file" => Signature(_key, of: [1, 2, 3]),
            _ => null,
        };
        if (there is not null) _files[Setup + ".sig"] = there;
        var updater = With(_key, _spare);
        await Through(updater);
        Assert.Empty(_started);
        Assert.DoesNotContain(Setup, _asked);
        Assert.Equal("The signature is missing or wrong. Don't install this update, check again later.", updater.Error);
        // It is offered no more, and its notes are gone: only a new check brings it back.
        Assert.Equal((Updater.Step.Idle, null), (updater.State, updater.Update));
    }

    [Fact]
    public async Task A_signature_that_does_not_come_through_can_be_tried_again()
    {
        _files[Setup + ".sig"] = Signature(_key);
        var updater = With(_key);
        await updater.CheckAsync();
        byte[] kept = _files[Setup + ".sig"];
        _files.Remove(Setup + ".sig");
        await updater.DownloadAsync();
        Assert.Equal(Updater.Step.Available, updater.State);
        Assert.Contains("404", updater.Error);
        _files[Setup + ".sig"] = kept;
        await updater.DownloadAsync();
        Assert.Equal((Updater.Step.Ready, null), (updater.State, updater.Error));
    }

    [Fact]
    public async Task An_installer_exchanged_after_its_download_is_not_started()
    {
        _files[Setup + ".sig"] = Signature(_key);
        foreach (var keys in new ECDsa[][] { [], [_key] })
        {
            var updater = With(keys);
            // One of the same size.
            await Through(updater, setup => { byte[] other = File.ReadAllBytes(setup); other[1000] ^= 1; File.WriteAllBytes(setup, other); });
            Assert.Empty(_started);
            Assert.Equal((Updater.Step.Available, "The installer changed. Download it again."), (updater.State, updater.Error));
        }
    }

    [Fact]
    public async Task While_an_installer_is_started_it_can_not_be_exchanged()
    {
        _files[Setup + ".sig"] = Signature(_key);
        var updater = With(_key);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        string? began = null;
        Updater.Launch(updater.Update!, [Open(_key)], start =>
        {
            began = start.FileName;
            Assert.ThrowsAny<IOException>(() => new FileStream(began, FileMode.Open, FileAccess.Write, FileShare.None).Dispose());
            // Only Windows keeps a file that is open from being written by all, moved or deleted.
            if (!OperatingSystem.IsWindows()) return;
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(began, "another"));
            Assert.ThrowsAny<IOException>(() => File.Move(began, began + ".old"));
            Assert.ThrowsAny<IOException>(() => File.Delete(began));
            Assert.NotNull(Record.Exception(() => Directory.Move(Path.GetDirectoryName(began)!, Path.GetDirectoryName(began) + ".old")));
        });
        Assert.Equal(Sha(_files[Setup]), Sha(File.ReadAllBytes(began!)));
    }

    [Fact]
    public async Task What_is_started_is_checked_against_its_signature_once_more()
    {
        // As if what GitHub lists had been changed along with the file.
        _files[Setup + ".sig"] = Signature(_key);
        var updater = With(_key);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        byte[] other = [.. _files[Setup]];
        other[1000] ^= 1;
        File.WriteAllBytes(updater.Update!.PathIn(Updater.Folder), other);
        Assert.Contains("signature", Assert.ThrowsAny<Exception>(() => Updater.Launch(updater.Update with { Sha256 = Sha(other) }, [Open(_key)], _ => _started.Add(""))).Message);
        Assert.Empty(_started);
    }

    [Fact]
    public void The_updates_page_says_that_an_update_is_not_signed() => Ui.Run(() =>
    {
        using var d = new Desk();
        var updater = With(_key);
        d.Studio.Updates = updater;
        var settings = new SettingsDialog(d.Studio);
        settings.Show(d.Window);
        settings.ShowPage("Updates");
        var h = new Hand(settings);
        string[] Texts() => [.. h.Seen<TextBlock>().Select(t => t.Text ?? "")];
        updater.CheckAsync().ContinueWith(_ => { });
        Ui.Until(() => updater.State == Updater.Step.Available, "the check");
        Ui.Pump(50);
        Assert.Contains("What is new", Texts());
        updater.DownloadAsync().ContinueWith(_ => { });
        Ui.Until(() => updater.State == Updater.Step.Idle, "the signature's check");
        Ui.Pump(50);
        Assert.Contains(updater.Error, Texts());
        Assert.DoesNotContain("What is new", Texts());
        Assert.Contains("Check now", Texts());
        settings.Close();
    });

    /// <summary>Setup opens AHS while it still runs itself, so its file can't go at that moment.</summary>
    [Fact]
    public async Task A_used_installer_goes_as_soon_as_it_has_ended()
    {
        if (!OperatingSystem.IsWindows()) return;            // elsewhere a program's file can go while it runs
        string used = Path.Combine(Updater.Folder, Updater.Current.ToString(), $"AHS-{Updater.Current}-setup.exe");
        string failed = Path.Combine(Updater.Folder, Newer, Setup);
        foreach (string file in new[] { used, failed }) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), used, overwrite: true);
        File.WriteAllBytes(failed, _files[Setup]);
        using var runs = Process.Start(new ProcessStartInfo(used, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var start = With().AtStart();
            await Task.Delay(1500);
            Assert.False(runs.HasExited);
            Assert.True(File.Exists(used));
            runs.Kill();
            Assert.True(await Gone(Path.GetDirectoryName(used)!), "The used installer is still there.");
            await start;
            // The one that is newer than this copy was not installed.
            Assert.True(File.Exists(failed));
        }
        finally
        {
            if (!runs.HasExited) runs.Kill();
            runs.WaitForExit();
            await Gone(used);
            Directory.Delete(Updater.Folder, recursive: true);
        }
    }

    private static async Task<bool> Gone(string path)
    {
        for (int i = 0; i < 100 && Path.Exists(path); i++) await Task.Delay(50);
        return !Path.Exists(path);
    }

    [Fact]
    public async Task An_update_that_failed_is_tried_again_without_another_download()
    {
        await Through(With());
        Assert.Single(_started);
        // AHS opens again, and is the version it was.
        var again = With();
        await again.AtStart();
        _asked.Clear();
        await Through(again);
        Assert.Equal((2, null), (_started.Count, again.Error));
        Assert.DoesNotContain(Setup, _asked);
    }

    [Fact]
    public void A_small_update_is_not_started_over_other_models()
    {
        // This copy has no models beside it at all.
        var version = AppVersion.TryParse("9.9.9")!;
        var small = new AppUpdate(version, "", "", "", UpdateFeed.SmallName(version, "0a1b2c3d"), "", 1, "");
        Assert.True(small.IsSmall);
        Assert.Contains("models", Assert.ThrowsAny<Exception>(() => Updater.Launch(small, [], _ => Assert.Fail("started"))).Message);
        // The whole one is not held up by that; here it is only not there.
        var whole = small with { FileName = "AHS-9.9.9-setup.exe" };
        Assert.False(whole.IsSmall);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => Updater.Launch(whole, [], _ => Assert.Fail("started"))));
    }
}
