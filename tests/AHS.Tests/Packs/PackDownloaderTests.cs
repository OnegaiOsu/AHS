using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using AHS.Core.Inference;
using AHS.Core.Packs;

namespace AHS.Tests.Packs;

/// <summary>The downloader against a local HTTP server: a dead first mirror, a corrupt file, an interrupted download.</summary>
public sealed class PackDownloaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-packs-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _listener = new();
    private readonly byte[] _good;
    private readonly string _goodHash;
    private readonly string _prefix;
    private int _flakyHits, _busyHits, _flakyZipHits;
    private readonly byte[] _dllA = new byte[500_000], _dllB = new byte[400_000], _zip;
    private readonly string _zipHash;
    /// <summary>Another archive with the same two files in it, as another source has it.</summary>
    private readonly byte[] _otherZip;
    private readonly List<string> _log = [];

    public PackDownloaderTests()
    {
        Directory.CreateDirectory(_folder);
        _good = new byte[3_000_000];
        new Random(7).NextBytes(_good);
        new Random(11).NextBytes(_dllA);
        new Random(12).NextBytes(_dllB);
        _zip = Zipped(("root/bin/a.dll", _dllA), ("root/bin/b.dll", _dllB), ("root/readme.txt", [1, 2, 3]));
        _otherZip = Zipped(("notes.txt", new byte[900_000]), ("other/bin/b.dll", _dllB), ("other/bin/a.dll", _dllA));
        _zipHash = Convert.ToHexString(SHA256.HashData(_zip)).ToLowerInvariant();
        _goodHash = Convert.ToHexString(SHA256.HashData(_good)).ToLowerInvariant();
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        _prefix = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _ = Task.Run(Serve);
    }

    private static byte[] Zipped(params (string Name, byte[] Data)[] files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in files)
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(data);
            }
        return ms.ToArray();
    }

    private long _endlessSent;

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
                case "/endless.bin":
                    ctx.Response.SendChunked = true;
                    for (int i = 0; i < 400; i++) { ctx.Response.OutputStream.Write(_good); Interlocked.Add(ref _endlessSent, _good.Length); Thread.Sleep(5); }
                    ctx.Response.Close();
                    break;
                case "/missing.bin": ctx.Response.StatusCode = 404; ctx.Response.Close(); break;
                case "/pack.zip": Send(ctx, _zip); break;
                case "/halfpack.zip": SendHalf(ctx, _zip); break;
                case "/otherpack.zip": Send(ctx, _otherZip); break;
                case "/halfotherpack.zip": SendHalf(ctx, _otherZip); break;
                case "/half.bin": SendHalf(ctx, _good); break;
                case "/otherrange.bin":
                    // Asked for the rest, it sends another part of the file than the one asked for.
                    if (ctx.Request.Headers["Range"] is null) { Send(ctx, _good); break; }
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers["Content-Range"] = $"bytes 500000-{_good.Length - 1}/{_good.Length}";
                    ctx.Response.ContentLength64 = _good.Length - 500_000;
                    ctx.Response.OutputStream.Write(_good, 500_000, _good.Length - 500_000);
                    ctx.Response.Close();
                    break;
                case "/badpack.zip": Send(ctx, _zip.Select(b => (byte)(b ^ 0x55)).ToArray()); break;
                case "/flakypack.zip":
                    if (Interlocked.Increment(ref _flakyZipHits) == 1)
                    {
                        ctx.Response.ContentLength64 = _zip.Length;
                        ctx.Response.OutputStream.Write(_zip, 0, _zip.Length / 2);
                        ctx.Response.OutputStream.Flush();
                        ctx.Response.Abort();
                    }
                    else Send(ctx, _zip);
                    break;
                case "/busy.bin":
                    // Answers 503 twice, then serves.
                    if (Interlocked.Increment(ref _busyHits) <= 2) { ctx.Response.StatusCode = 503; ctx.Response.Close(); }
                    else Send(ctx, _good);
                    break;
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

    /// <summary>The connection drops at half of it, every time.</summary>
    private static void SendHalf(HttpListenerContext ctx, byte[] data)
    {
        long from = 0;
        if (ctx.Request.Headers["Range"] is { } r && long.TryParse(r["bytes=".Length..].TrimEnd('-'), out from))
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["Content-Range"] = $"bytes {from}-{data.Length - 1}/{data.Length}";
        }
        ctx.Response.ContentLength64 = data.Length - from;
        ctx.Response.OutputStream.Write(data, (int)from, (int)Math.Max(0, data.Length / 2 - from));
        ctx.Response.OutputStream.Flush();
        ctx.Response.Abort();
    }

    private PackInfo Pack(params string[] urls) =>
        new("test", "Test pack", "", PackInfo.Models, [new PackFile("m/model.onnx", _good.Length, _goodHash, urls.Select(u => u.StartsWith("http") ? u : _prefix + u).ToList())]);

    private static PackDownloader Fast() => new(options: new PackDownloadOptions { RetryDelay = TimeSpan.FromMilliseconds(10), StallTimeout = TimeSpan.FromSeconds(10) });

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>A pack whose two files come out of one zip (a second, equally good source can be given).</summary>
    private PackInfo ZipPack(params string[] urls) =>
        new("zip", "Zip pack", "", PackInfo.Gpu,
            [new PackFile("a.dll", _dllA.Length, Hex(_dllA), [], "z", "bin/a.dll"), new PackFile("sub/b.dll", _dllB.Length, Hex(_dllB), [], "z", "bin/b.dll")],
            Archives: [new PackArchive("z", urls.Select(u => new PackSource(u.StartsWith("http") ? u : _prefix + u, _zip.Length, _zipHash, "root/")).ToList())]);

    /// <summary>The same two files from two sources that have different archives of them.</summary>
    private PackInfo TwoZips(string first, string second) => ZipPack(first) with
    {
        Archives = [new PackArchive("z", [new PackSource(_prefix + first, _zip.Length, _zipHash, "root/"), new PackSource(_prefix + second, _otherZip.Length, Hex(_otherZip), "other/")])],
    };

    private string Target => Path.Combine(_folder, "target");
    private string Dest => Path.Combine(Target, "m", "model.onnx");

    [Fact]
    public async Task A_dead_first_mirror_falls_over_to_the_next()
    {
        await Fast().InstallAsync(Pack("http://127.0.0.1:1/dead.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        Assert.False(File.Exists(Dest + ".part"));
    }

    [Fact]
    public async Task A_mirror_that_answers_not_found_falls_over_to_the_next()
    {
        await Fast().InstallAsync(Pack("missing.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
    }

    [Fact]
    public async Task A_corrupt_file_is_rejected_by_its_checksum_and_never_resumed_from()
    {
        await Fast().InstallAsync(Pack("corrupt.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.DoesNotContain(_log, l => l.StartsWith("/good.bin bytes="));    // the bad bytes were thrown away: a whole fetch, not a resume
    }

    [Fact]
    public async Task Only_corrupt_mirrors_fail_with_a_message_and_leave_no_file()
    {
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(Pack("corrupt.bin"), Target));
        Assert.Contains("checksum", e.Message);
        Assert.False(File.Exists(Dest));
        Assert.False(File.Exists(Dest + ".part"));
    }

    [Fact]
    public async Task A_download_that_goes_past_its_size_is_ended()
    {
        // A page that never ends would fill the disk; the next source gets its turn.
        await Fast().InstallAsync(Pack("endless.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        Assert.True(Interlocked.Read(ref _endlessSent) < 200L * _good.Length);
    }

    [Fact]
    public async Task An_interrupted_download_resumes_where_it_stopped()
    {
        var pack = Pack("flaky.bin");
        var once = new PackDownloader(options: new PackDownloadOptions { Attempts = 1 });
        var downloader = Fast();
        await Assert.ThrowsAsync<PackDownloadException>(() => once.InstallAsync(pack, Target));            // the connection drops at 40 %, no retry allowed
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
        await Fast().InstallAsync(Pack("good.bin"), Target);
        lock (_log) Assert.Empty(_log);
    }

    [Fact]
    public async Task A_pack_without_a_cleared_source_is_refused_with_the_reason()
    {
        var pack = Pack("good.bin") with { Disabled = "no cleared source for these weights" };
        var e = await Assert.ThrowsAsync<PackUnavailableException>(() => Fast().InstallAsync(pack, Target));
        Assert.Contains("no cleared source", e.Message);
        lock (_log) Assert.Empty(_log);
    }

    [Fact]
    public async Task Status_follows_the_files_in_the_folders_searched()
    {
        var pack = Pack("good.bin");
        Assert.Equal(PackState.Missing, PackStore.Status(pack, [Target]).State);
        Assert.Equal(PackState.Unavailable, PackStore.Status(pack with { Disabled = "x" }, [Target]).State);
        await Fast().InstallAsync(pack, Target);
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

    [Fact]
    public async Task A_busy_server_is_retried_on_the_same_source_before_giving_up_on_it()
    {
        await Fast().InstallAsync(Pack("busy.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.Equal(3, _log.Count(l => l.StartsWith("/busy.bin")));
    }

    [Fact]
    public async Task A_source_that_keeps_failing_is_tried_three_times_then_the_next_one_is_used()
    {
        var notes = new List<string?>();
        await Fast().InstallAsync(Pack("busy.bin", "good.bin"), Target, new SyncProgress<PackProgress>(p => notes.Add(p.Note)));
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        Assert.Contains(notes, n => n is not null && n.Contains("Next try in "));
    }

    [Fact]
    public async Task When_every_source_fails_the_message_names_each_and_says_the_download_resumes()
    {
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(Pack("missing.bin", "http://127.0.0.1:1/dead.bin"), Target));
        Assert.StartsWith("Could not download m/model.onnx: ", e.Message);
        Assert.Contains("404", e.Message);
        Assert.Contains("127.0.0.1:1", e.Message);
        Assert.Contains("continues where it stopped", e.Message);
    }

    /// <summary>A lost connection comes back; a wrong file or one that is not there stays so.</summary>
    [Fact]
    public async Task Only_a_failure_of_the_connection_is_one_that_may_pass()
    {
        async Task<bool> MayPass(params string[] urls) => (await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(Pack(urls), Target))).MayPass;
        Assert.True(await MayPass("http://127.0.0.1:1/dead.bin"));
        Assert.True(await MayPass("missing.bin", "http://127.0.0.1:1/dead.bin"));
        Assert.False(await MayPass("missing.bin", "corrupt.bin"));
    }

    [Fact]
    public async Task A_disk_without_the_room_is_said_before_anything_is_fetched()
    {
        PackDownloader With(long? free) => new(options: new PackDownloadOptions { FreeSpace = _ => free });
        long room = _dllA.Length + _dllB.Length + _zip.Length;
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => With(room - 1).InstallAsync(ZipPack("pack.zip"), Target));
        Assert.Matches(@"^Zip pack needs 0\.0 GB on [A-Z]:\\, which has 0\.0 GB left\.$", e.Message);
        Assert.False(e.MayPass);
        lock (_log) Assert.Empty(_log);
        // What an earlier run left is there already.
        string part = Path.Combine(Directory.CreateDirectory(Path.Combine(Target, PackDownloader.ArchiveFolder)).FullName, "z.zip.part");
        await File.WriteAllBytesAsync(part, _zip[..1000]);
        await With(room - 1000).InstallAsync(ZipPack("pack.zip"), Target);
        await With(null).InstallAsync(Pack("good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
    }

    [Theory]
    [InlineData("581.29, 8.9", Gpu.Fit.Fits)]
    [InlineData("621.24, 12.0", Gpu.Fit.Fits)]
    [InlineData("580.88, 7.5", Gpu.Fit.Fits)]
    [InlineData("576.80, 8.6", Gpu.Fit.OldDriver)]
    [InlineData("581.29, 6.1", Gpu.Fit.OldCard)]
    [InlineData("Field \"compute_cap\" is not a valid field to query.", Gpu.Fit.OldDriver)]
    [InlineData("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.", Gpu.Fit.NoCard)]
    [InlineData("", Gpu.Fit.NoCard)]
    public void The_GPU_pack_is_for_cards_and_drivers_that_run_its_CUDA(string said, Gpu.Fit fit) => Assert.Equal(fit, Gpu.FitOf(said));

    [Fact]
    public async Task Files_are_unpacked_from_an_archive_and_each_checked_and_the_archive_is_removed()
    {
        await Fast().InstallAsync(ZipPack("pack.zip"), Target);
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        Assert.Equal(_dllB, await File.ReadAllBytesAsync(Path.Combine(Target, "sub", "b.dll")));
        Assert.False(Directory.Exists(Path.Combine(Target, PackDownloader.ArchiveFolder)));
        Assert.Empty(Directory.GetFiles(Target, "*.part", SearchOption.AllDirectories));
        lock (_log) Assert.Single(_log);                       // one archive fetch for two files
    }

    [Fact]
    public async Task An_archive_with_the_wrong_checksum_is_rejected_and_the_next_source_used()
    {
        await Fast().InstallAsync(ZipPack("badpack.zip", "pack.zip"), Target);
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        lock (_log) Assert.DoesNotContain(_log, l => l.StartsWith("/pack.zip bytes="));    // the bad bytes were not resumed from
    }

    [Fact]
    public async Task Only_a_wrong_archive_fails_and_leaves_no_files()
    {
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(ZipPack("badpack.zip"), Target));
        Assert.Contains("checksum", e.Message);
        Assert.False(File.Exists(Path.Combine(Target, "a.dll")));
        Assert.Empty(Directory.GetFiles(Target, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_file_whose_hash_differs_from_the_manifest_is_not_installed_even_from_a_good_archive()
    {
        var pack = ZipPack("pack.zip");
        pack = pack with { Files = [pack.Files[0] with { Sha256 = new string('0', 64) }, pack.Files[1]] };
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(pack, Target));
        Assert.Contains("not the expected file", e.Message);
        Assert.False(File.Exists(Path.Combine(Target, "a.dll")));
    }

    [Fact]
    public async Task An_interrupted_archive_download_resumes_and_the_state_survives_a_new_downloader()
    {
        var pack = ZipPack("flakypack.zip");
        var first = new PackDownloader(options: new PackDownloadOptions { Attempts = 1, RetryDelay = TimeSpan.FromMilliseconds(10) });
        await Assert.ThrowsAsync<PackDownloadException>(() => first.InstallAsync(pack, Target));        // drops at 50 %
        string part = Path.Combine(Target, PackDownloader.ArchiveFolder, "z.zip.part");
        Assert.InRange(new FileInfo(part).Length, 1, _zip.Length - 1);
        await Fast().InstallAsync(pack, Target);                                                          // "after a restart"
        Assert.Equal(_dllB, await File.ReadAllBytesAsync(Path.Combine(Target, "sub", "b.dll")));
        lock (_log) Assert.Contains(_log, l => l.StartsWith("/flakypack.zip bytes=") && l.EndsWith("-"));
    }

    [Fact]
    public async Task An_archive_that_is_complete_but_was_never_unpacked_is_used_without_downloading_again()
    {
        string folder = Path.Combine(Target, PackDownloader.ArchiveFolder);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "z.zip.part"), _zip);
        await Fast().InstallAsync(ZipPack("pack.zip"), Target);
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        lock (_log) Assert.Empty(_log);
    }

    [Fact]
    public async Task When_a_source_stops_halfway_the_next_one_begins_its_own_archive_and_finishes()
    {
        var seen = new List<PackProgress>();
        await Fast().InstallAsync(TwoZips("halfpack.zip", "otherpack.zip"), Target, new SyncProgress<PackProgress>(seen.Add));
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        Assert.Equal(_dllB, await File.ReadAllBytesAsync(Path.Combine(Target, "sub", "b.dll")));
        lock (_log) Assert.Equal("/otherpack.zip ", Assert.Single(_log, l => l.StartsWith("/otherpack.zip")));
        // Nothing of either is left, and what there is to download was that source's.
        Assert.False(Directory.Exists(Path.Combine(Target, PackDownloader.ArchiveFolder)));
        Assert.All(seen, p => Assert.InRange(p.TotalBytes, 0, p.PackSize));
        Assert.Equal((_otherZip.Length, _otherZip.Length), (seen[^1].TotalBytes, seen[^1].PackSize));
    }

    /// <summary>A downloader on a disk that holds this much: what is in the target folder takes its place there.</summary>
    private PackDownloader OnADisk(long size) => new(options: new PackDownloadOptions { RetryDelay = TimeSpan.FromMilliseconds(10), FreeSpace = _ => size - Used() });
    private long Used() => Directory.Exists(Target) ? new DirectoryInfo(Target).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;

    [Fact]
    public async Task A_source_with_a_larger_archive_is_not_begun_without_the_room_for_it()
    {
        // Room for what the first source has, and nearly for the second one's.
        var disk = OnADisk(_dllA.Length + _dllB.Length + _otherZip.Length - 1);
        var e = await Assert.ThrowsAsync<PackDownloadException>(() => disk.InstallAsync(TwoZips("halfpack.zip", "otherpack.zip"), Target));
        Assert.Matches(@"its archive needs 0\.0 GB on [A-Z]:\\, which has 0\.0 GB left", e.Message);
        lock (_log) Assert.DoesNotContain(_log, l => l.StartsWith("/otherpack.zip"));
        // The first goes on later where it stopped.
        lock (_log) _log.Clear();
        await disk.InstallAsync(TwoZips("pack.zip", "otherpack.zip"), Target);
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        lock (_log) Assert.Matches(@"^/pack\.zip bytes=[1-9]\d*-$", Assert.Single(_log));
    }

    [Fact]
    public async Task What_the_first_source_left_makes_room_for_a_larger_archive()
    {
        long size = _dllA.Length + _dllB.Length + _otherZip.Length, most = 0;
        await OnADisk(size).InstallAsync(TwoZips("halfpack.zip", "otherpack.zip"), Target, new SyncProgress<PackProgress>(_ => most = Math.Max(most, Used())));
        Assert.Equal(_dllB, await File.ReadAllBytesAsync(Path.Combine(Target, "sub", "b.dll")));
        // The two files need the rest.
        Assert.Equal(_otherZip.Length, most);
        Assert.False(Directory.Exists(Path.Combine(Target, PackDownloader.ArchiveFolder)));
    }

    [Fact]
    public async Task Each_source_goes_on_later_with_what_it_had_sent()
    {
        var once = new PackDownloader(options: new PackDownloadOptions { Attempts = 1 });
        await Assert.ThrowsAsync<PackDownloadException>(() => once.InstallAsync(TwoZips("halfpack.zip", "halfotherpack.zip"), Target));
        await Fast().InstallAsync(TwoZips("missing.bin", "otherpack.zip"), Target);
        Assert.Equal(_dllA, await File.ReadAllBytesAsync(Path.Combine(Target, "a.dll")));
        lock (_log) Assert.Matches(@"^/otherpack\.zip bytes=[1-9]\d*-$", Assert.Single(_log, l => l.StartsWith("/otherpack.zip")));
        Assert.False(Directory.Exists(Path.Combine(Target, PackDownloader.ArchiveFolder)));
    }

    [Fact]
    public async Task A_second_address_of_the_same_file_goes_on_where_the_first_stopped()
    {
        await Fast().InstallAsync(Pack("half.bin", "good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.StartsWith("/good.bin bytes=", Assert.Single(_log, l => l.StartsWith("/good.bin")));
    }

    [Fact]
    public async Task An_answer_with_another_range_than_the_one_asked_for_is_not_taken()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Dest)!);
        await File.WriteAllBytesAsync(Dest + ".part", _good[..1_000_000]);
        var once = new PackDownloader(options: new PackDownloadOptions { Attempts = 1 });
        await once.InstallAsync(Pack("otherrange.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.Equal(["/otherrange.bin bytes=1000000-", "/otherrange.bin "], _log);
    }

    [Fact]
    public async Task A_resumed_file_that_is_wrong_is_fetched_once_more_from_its_beginning()
    {
        // What was there is of another file.
        async Task Begun() { Directory.CreateDirectory(Path.GetDirectoryName(Dest)!); await File.WriteAllBytesAsync(Dest + ".part", new byte[1000]); }
        await Begun();
        await Fast().InstallAsync(Pack("good.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) { Assert.Equal(["/good.bin bytes=1000-", "/good.bin "], _log); _log.Clear(); }
        // Only once: the source has the wrong one itself.
        File.Delete(Dest);
        await Begun();
        Assert.Contains("checksum", (await Assert.ThrowsAsync<PackDownloadException>(() => Fast().InstallAsync(Pack("corrupt.bin"), Target))).Message);
        lock (_log) Assert.Equal(["/corrupt.bin bytes=1000-", "/corrupt.bin "], _log);
    }

    [Fact]
    public async Task Progress_covers_the_whole_pack_with_speed_and_the_source()
    {
        var seen = new List<PackProgress>();
        await Fast().InstallAsync(ZipPack("pack.zip"), Target, new SyncProgress<PackProgress>(seen.Add));
        Assert.All(seen, p => Assert.Equal(_zip.Length, p.PackSize));
        Assert.Contains(seen, p => p.Source.StartsWith("127.0.0.1"));
        Assert.Equal(_zip.Length, seen.Max(p => p.TotalBytes));
        Assert.Contains(seen, p => p.Note == "Unpacking");
    }

    [Fact]
    public void An_archive_pack_counts_the_archive_once_as_what_there_is_to_download()
    {
        var pack = ZipPack("pack.zip");
        Assert.Equal(_zip.Length, pack.TotalDownloadBytes);
        Assert.Equal(_dllA.Length + _dllB.Length, pack.TotalBytes);
        Assert.Equal(_zip.Length, PackStore.Status(pack, [Target]).BytesMissing);
        var back = PackManifest.Parse(new PackManifest(2, [pack]).ToJson());
        Assert.Equal("bin/a.dll", back.Packs[0].Files[0].Entry);
        Assert.Equal("root/", back.Packs[0].FindArchive("Z")!.Sources[0].Root);
    }

    /// <summary>Runs the handler on the reporting thread (Progress&lt;T&gt; would post it to the pool and reorder).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { lock (this) report(value); }
    }

    [Fact]
    public async Task A_dropped_connection_is_resumed_automatically_by_the_retry()
    {
        await Fast().InstallAsync(Pack("flaky.bin"), Target);
        Assert.Equal(_good, await File.ReadAllBytesAsync(Dest));
        lock (_log) Assert.Contains(_log, l => l.StartsWith("/flaky.bin bytes=") && l.EndsWith("-"));
    }
}
