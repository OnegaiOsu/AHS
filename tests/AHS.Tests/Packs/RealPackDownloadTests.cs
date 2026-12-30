using HSAssist.Core.Packs;

namespace HSAssist.Tests.Packs;

/// <summary>
/// Opt-in (HSASSIST_REAL_PACKS = an empty folder, HSASSIST_REPO = the repository, optional HSASSIST_PACK_IDS = comma
/// separated pack ids, HSASSIST_REPORT = a log file): downloads the shipped packs.json's packs from the real sources
/// through the real downloader and checks every installed file against the list.
/// </summary>
public sealed class RealPackDownloadTests
{
    private static string? Opt(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    [Fact]
    public async Task The_shipped_packs_download_from_their_real_sources_and_every_file_matches()
    {
        if (Opt("HSASSIST_REAL_PACKS") is not { } target || Opt("HSASSIST_REPO") is not { } repo) return;
        var manifest = PackManifest.Load(Path.Combine(repo, "src", "HSAssist.Desktop", PackManifest.FileName));
        var ids = (Opt("HSASSIST_PACK_IDS") ?? string.Join(",", manifest.Packs.Where(p => p.Disabled is null).Select(p => p.Id))).Split(',');
        string? report = Opt("HSASSIST_REPORT");
        void Log(string line) { if (report is not null) File.AppendAllText(report, line + Environment.NewLine); }
        foreach (var id in ids)
        {
            var pack = manifest.Find(id) ?? throw new InvalidOperationException("no pack " + id);
            string root = Path.Combine(target, pack.Kind);
            var lastLine = DateTime.MinValue;
            var progress = new Progress<PackProgress>(p =>
            {
                if (DateTime.UtcNow - lastLine < TimeSpan.FromSeconds(10) && p.Note is null) return;
                lastLine = DateTime.UtcNow;
                Log($"{DateTime.Now:HH:mm:ss} {id} {p.File} {p.TotalBytes / 1048576} of {p.PackSize / 1048576} MB from {p.Source} {p.BytesPerSecond / 1048576:0.0} MB/s {p.Remaining?.TotalSeconds:0} s left {p.Note}");
            });
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await new PackDownloader().InstallAsync(pack, root, progress);
            Log($"{id}: installed in {clock.Elapsed.TotalSeconds:0} s");
            foreach (var file in pack.Files)
            {
                string path = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
                Assert.Equal(file.Size, new FileInfo(path).Length);
                Assert.Equal(file.Sha256.ToLowerInvariant(), PackStore.Sha256Of(path));
                Log($"  ok {file.Path} {file.Size} {file.Sha256}");
            }
            Assert.Equal(PackState.Installed, PackStore.Status(pack, [root]).State);
            Assert.False(Directory.Exists(Path.Combine(root, PackDownloader.ArchiveFolder)));
        }
    }
}
