using System.Net;
using System.Security.Cryptography;
using HSAssist.Core.Packs;

namespace HSAssist.Tests.Packs;

/// <summary>The downloader against a local HTTP server: a dead first mirror, a corrupt file, an interrupted download.</summary>
public sealed class PackDownloaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-packs-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _listener = new();
    private readonly byte[] _good;
    private readonly string _goodHash;
    private readonly string _prefix;
    private int _flakyHits;
    private readonly List<string> _log = [];

    public PackDownloaderTests()
    {
        Directory.CreateDirectory(_folder);
        _good = new byte[3_000_000];
        new Random(7).NextBytes(_good);
        _goodHash = Convert.ToHexString(SHA256.HashData(_good)).ToLowerInvariant();
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        _prefix = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _ = Task.Run(Serve);
    }

    public void Dispose()
    {
        _listener.Close();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        string path = ctx.Request.Url!.AbsolutePath;
        string range = ctx.Request.Headers["Range"] ?? "";
        lock (_log) _log.Add($"{path} {range}");
        try
        {
            switch (path)
            {
                case "/good.bin": Send(ctx, _good); break;
                case "/corrupt.bin": Send(ctx, _good.Select(b => (byte)(b ^ 0x55)).ToArray()); break;
                case "/missing.bin": ctx.Response.StatusCode = 404; ctx.Response.Close(); break;
                case "/flaky.bin":
                    // The first request sends 40 % and drops the connection; later ones are served (and resumed) normally.
                    if (Interlocked.Increment(ref _flakyHits) == 1)
                    {
                        ctx.Response.ContentLength64 = _good.Length;
                        ctx.Response.OutputStream.Write(_good, 0, _good.Length * 4 / 10);
                        ctx.Response.OutputStream.Flush();
                        ctx.Response.Abort();
                    }
                    else Send(ctx, _good);
                    break;
            }
        }
        catch (Exception) { /* the client went away */ }
    }

    private static void Send(HttpListenerContext ctx, byte[] data)
    {
        long from = 0;
        if (ctx.Request.Headers["Range"] is { } r && r.StartsWith("bytes=") && long.TryParse(r["bytes=".Length..].TrimEnd('-'), out from))
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["Content-Range"] = $"bytes {from}-{data.Length - 1}/{data.Length}";
        }
        ctx.Response.ContentLength64 = data.Length - from;
        ctx.Response.OutputStream.Write(data, (int)from, (int)(data.Length - from));
        ctx.Response.Close();
    }

    private PackInfo Pack(params string[] urls) =>
        new("test", "Test pack", "", PackInfo.Models, [new PackFile("m/model.onnx", _good.Length, _goodHash, urls.Select(u => u.StartsWith("http") ? u : _prefix + u).ToList())]);

    private string Target => Path.Combine(_folder, "target");
    private string Dest => Path.Combine(Target, "m", "model.onnx");

    [Fact]
    public async Task A_dead_first_mirror_falls_over_to_the_next()
    {
        await new PackDownloader().InstallAsync(Pack("http://127.0.0.1:1/dead.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        Assert.False(File.Exists(Dest + ".part"));
    }

    [Fact]
    public async Task A_mirror_that_answers_not_found_falls_over_to_the_next()
    {
        await new PackDownloader().InstallAsync(Pack("missing.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
    }

    [Fact]
    public async Task A_corrupt_file_is_rejected_by_its_checksum_and_never_resumed_from()
    {
        await new PackDownloader().InstallAsync(Pack("corrupt.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.DoesNotContain(_log, l => l.StartsWith("/good.bin bytes="));    // the bad bytes were thrown away: a whole fetch, not a resume
    }

    [Fact]
    public async Task Only_corrupt_mirrors_fail_with_a_message_and_leave_no_file()
    {
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => new PackDownloader().InstallAsync(Pack("corrupt.bin"), Target));
        Assert.Contains("checksum", e.Message);
        Assert.False(File.Exists(Dest));
        Assert.False(File.Exists(Dest + ".part"));
    }

    [Fact]
    public async Task An_interrupted_download_resumes_where_it_stopped()
    {
        var pack = Pack("flaky.bin");
        var downloader = new PackDownloader();
        await Assert.ThrowsAsync<PackDownloadException>(() => downloader.InstallAsync(pack, Target));      // the connection drops at 40 %
        long partial = new FileInfo(Dest + ".part").Length;
        Assert.InRange(partial, 1, _good.Length - 1);
        var seen = new List<PackProgress>();
        await downloader.InstallAsync(pack, Target, new Progress<PackProgress>(seen.Add));
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.Contains(_log, l => l.StartsWith("/flaky.bin bytes=") && l.EndsWith("-"));
        Assert.False(File.Exists(Dest + ".part"));
        await Task.Delay(100);
        Assert.Equal(_good.Length, seen.Max(p => p.FileBytes));
    }

    [Fact]
    public async Task A_file_that_is_already_there_and_right_is_not_fetched_again()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Dest)!);
        await File.WriteAllBytesAsync(Dest, _good);
        await new PackDownloader().InstallAsync(Pack("good.bin"), Target);
        lock (_log) Assert.Empty(_log);
    }

    [Fact]
    public async Task A_pack_without_a_cleared_source_is_refused_with_the_reason()
    {
        var pack = Pack("good.bin") with { Disabled = "no cleared source for these weights" };
        var e = await Assert.ThrowsAsync<PackUnavailableException>(() => new PackDownloader().InstallAsync(pack, Target));
        Assert.Contains("no cleared source", e.Message);
        lock (_log) Assert.Empty(_log);
    }

    [Fact]
    public async Task Status_follows_the_files_in_the_folders_searched()
    {
        var pack = Pack("good.bin");
        Assert.Equal(PackState.Missing, PackStore.Status(pack, [Target]).State);
        Assert.Equal(PackState.Unavailable, PackStore.Status(pack with { Disabled = "x" }, [Target]).State);
        await new PackDownloader().InstallAsync(pack, Target);
        var status = PackStore.Status(pack, [Path.Combine(_folder, "elsewhere"), Target]);
        Assert.Equal(PackState.Installed, status.State);
        Assert.Equal(0, status.BytesMissing);
        await File.WriteAllBytesAsync(Dest, [1, 2, 3]);                  // wrong size: not installed
        Assert.Equal(PackState.Missing, PackStore.Status(pack, [Target]).State);
    }

    [Fact]
    public void The_manifest_round_trips()
    {
        var manifest = new PackManifest(1, [Pack("good.bin")]);
        var back = PackManifest.Parse(manifest.ToJson());
        Assert.Equal("test", back.Find("TEST")!.Id);
        Assert.Equal(_goodHash, back.Packs[0].Files[0].Sha256);
        Assert.Equal(_good.Length, back.Packs[0].TotalBytes);
    }
}
