using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace HSAssist.Core.Packs;

/// <param name="File">The file or archive being fetched.</param>
/// <param name="FileBytes">Bytes of it so far.</param>
/// <param name="TotalBytes">Bytes of everything to download for the pack so far (earlier files included).</param>
/// <param name="PackSize">Bytes of everything the pack still has to download.</param>
/// <param name="Source">The host being downloaded from.</param>
/// <param name="BytesPerSecond">Recent download speed; 0 until measured.</param>
/// <param name="Remaining">Estimated time left for the whole pack; null until the speed is known.</param>
/// <param name="Note">What is happening besides downloading: a retry and its reason, checking, unpacking.</param>
public sealed record PackProgress(
    string File, long FileBytes, long FileSize, long TotalBytes, long PackSize, string Source,
    double BytesPerSecond = 0, TimeSpan? Remaining = null, string? Note = null);

/// <summary>No source (mirror) gave a file whose size and SHA-256 match.</summary>
public sealed class PackDownloadException(string message, bool mayPass = false) : IOException(message)
{
    /// <summary>It failed by the connection, or a server that was busy: another try later may go through.</summary>
    public bool MayPass { get; } = mayPass;
}

/// <summary>The pack has no cleared source yet (see <see cref="PackInfo.Disabled"/>).</summary>
public sealed class PackUnavailableException(string message) : InvalidOperationException(message);

/// <summary>How hard a download tries before it moves to the next source.</summary>
public sealed record PackDownloadOptions
{
    /// <summary>Tries per source for a failure that may pass (connection lost, server busy, no data).</summary>
    public int Attempts { get; init; } = 3;

    /// <summary>Wait before the second try; doubles for each further one.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A transfer that delivers no data for this long counts as failed (and is retried, resuming).</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How much room there is where a folder is, in bytes; null when that is not known (a folder on another computer).</summary>
    public Func<string, long?> FreeSpace { get; init; } = folder =>
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    };
}

/// <summary>
/// Downloads a pack: each file (or each zip archive, once, with its files unpacked from it) into <c>name.part</c>,
/// resumed with a Range request after an interruption or a restart, checked against its size and SHA-256, then moved
/// into place. A failure that may pass is retried with a growing wait; a source that is dead, refuses, or serves a
/// wrong file is skipped for the next one. A file already there and right is not fetched again.
/// </summary>
public sealed class PackDownloader(HttpClient? client = null, PackDownloadOptions? options = null)
{
    private readonly HttpClient _http = client ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly PackDownloadOptions _options = options ?? new();

    /// <summary>Where unfinished archives wait inside the target folder (removed when empty).</summary>
    public const string ArchiveFolder = ".downloads";

    private sealed record Candidate(string Url, long Size, string Sha256);

    public async Task InstallAsync(PackInfo pack, string targetRoot, IProgress<PackProgress>? progress = null, CancellationToken cancel = default)
    {
        if (pack.Disabled is { } why) throw new PackUnavailableException($"{pack.Title} cannot be downloaded yet: {why}");

        var missing = pack.Files.Where(f => !IsInstalled(f, DestOf(targetRoot, f))).ToList();
        var plain = missing.Where(f => f.Archive is null).ToList();
        var archives = missing.Where(f => f.Archive is not null).GroupBy(f => f.Archive!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Archive: pack.FindArchive(g.Key) ?? throw new PackDownloadException($"{pack.Title}: the pack list names no archive \"{g.Key}\"."), Files: g.ToList()))
            .ToList();
        foreach (var (archive, _) in archives)
            if (archive.Sources.Count == 0) throw new PackDownloadException($"{archive.Id} has no source to download from.");
        long total = plain.Sum(f => f.Size) + archives.Sum(a => a.Archive.Sources[0].Size);
        // Each archive goes once its files are unpacked: the largest is what they need room beside them for.
        long room = missing.Sum(f => f.Size) + archives.Select(a => a.Archive.Sources[0].Size).DefaultIfEmpty().Max();
        if (_options.FreeSpace(targetRoot) is { } free && free < room - Begun(targetRoot, plain, archives.Select(a => a.Archive)))
            throw new PackDownloadException($"{pack.Title} needs {Gigabytes(room)} GB on {Path.GetPathRoot(Path.GetFullPath(targetRoot))}, which has {Gigabytes(free)} GB left.");
        var tracker = new Tracker(total, progress);

        foreach (var file in plain)
        {
            string dest = DestOf(targetRoot, file);
            await FetchAsync(file.Path, dest + ".part", file.Urls.Select(u => new Candidate(u, file.Size, file.Sha256)).ToList(), tracker, cancel).ConfigureAwait(false);
            File.Move(dest + ".part", dest, overwrite: true);
            tracker.Finish(file.Size);
        }
        foreach (var (archive, files) in archives)
            await InstallArchiveAsync(archive, files, targetRoot, tracker, cancel).ConfigureAwait(false);
    }

    private static string Gigabytes(long bytes) => (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What an earlier run has left of the downloads: it takes its place already.</summary>
    private static long Begun(string root, IEnumerable<PackFile> plain, IEnumerable<PackArchive> archives) =>
        plain.Select(f => DestOf(root, f) + ".part").Concat(archives.Select(a => PartOf(root, a))).Select(part => new FileInfo(part)).Where(part => part.Exists).Sum(part => part.Length);

    private static string PartOf(string root, PackArchive archive) => Path.Combine(root, ArchiveFolder, archive.Id + ".zip.part");

    private static string DestOf(string root, PackFile file) => Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsInstalled(PackFile file, string dest) =>
        File.Exists(dest) && new FileInfo(dest).Length == file.Size && PackStore.Sha256Of(dest) == file.Sha256.ToLowerInvariant();

    // ---- archives

    private async Task InstallArchiveAsync(PackArchive archive, List<PackFile> files, string targetRoot, Tracker tracker, CancellationToken cancel)
    {
        string folder = Path.Combine(targetRoot, ArchiveFolder);
        Directory.CreateDirectory(folder);
        string part = PartOf(targetRoot, archive);
        var used = await FetchAsync(archive.Id, part, archive.Sources.Select(s => new Candidate(s.Url, s.Size, s.Sha256)).ToList(), tracker, cancel).ConfigureAwait(false);
        var source = archive.Sources.First(s => s.Url == used.Url);

        tracker.Note(archive.Id, "Unpacking");
        try
        {
            using (var zip = ZipFile.OpenRead(part))
            {
                foreach (var file in files)
                {
                    cancel.ThrowIfCancellationRequested();
                    string name = source.Root + file.Entry;
                    var entry = zip.GetEntry(name) ?? throw new PackDownloadException($"{file.Path} is not in {archive.Id} (looked for {name}).");
                    string dest = DestOf(targetRoot, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    string tmp = dest + ".part";
                    await using (var input = entry.Open())
                    await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                        await input.CopyToAsync(output, cancel).ConfigureAwait(false);
                    if (new FileInfo(tmp).Length != file.Size || PackStore.Sha256Of(tmp) != file.Sha256.ToLowerInvariant())
                    {
                        File.Delete(tmp);
                        throw new PackDownloadException($"{file.Path} unpacked from {archive.Id} is not the expected file (size or checksum differs).");
                    }
                    File.Move(tmp, dest, overwrite: true);
                }
            }
        }
        catch (InvalidDataException e)
        {
            File.Delete(part);
            throw new PackDownloadException($"{archive.Id} could not be unpacked: {e.Message}");
        }
        File.Delete(part);
        try { Directory.Delete(folder); } catch (IOException) { /* another archive is still waiting there */ }
        tracker.Finish(source.Size);
    }

    // ---- one verified download with retries and mirrors

    /// <summary>Fetches the first candidate that arrives with the right size and SHA-256 into <paramref name="part"/>; returns it.</summary>
    private async Task<Candidate> FetchAsync(string label, string part, IReadOnlyList<Candidate> candidates, Tracker tracker, CancellationToken cancel)
    {
        if (candidates.Count == 0) throw new PackDownloadException($"{label} has no source to download from.");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        var errors = new List<string>();
        bool mayPass = false;
        foreach (var candidate in candidates)
        {
            string host = Host(candidate.Url);
            for (int attempt = 1; attempt <= _options.Attempts; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                string failure;
                bool retry;
                try
                {
                    await DownloadAsync(candidate, label, part, tracker, cancel).ConfigureAwait(false);
                    long length = new FileInfo(part).Length;
                    if (length < candidate.Size) throw new IOException($"the transfer ended after {length} of {candidate.Size} bytes");
                    tracker.Note(label, "Checking the download", host);
                    if (length > candidate.Size || PackStore.Sha256Of(part) != candidate.Sha256.ToLowerInvariant())
                    {
                        File.Delete(part);           // a wrong file must not be resumed by the next source
                        errors.Add($"{host}: the file's checksum does not match (a corrupt or different file)");
                        break;
                    }
                    return candidate;
                }
                catch (HttpRequestException e) when (e.StatusCode is { } code && (int)code is >= 400 and < 500 && code is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
                {
                    errors.Add($"{host}: the server answered {(int)code} {code}");
                    break;                           // refused or not there: retrying the same address will not help
                }
                catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
                {
                    failure = e is OperationCanceledException or TimeoutException ? $"no data for {_options.StallTimeout.TotalSeconds:0} s" : e.Message;
                    retry = attempt < _options.Attempts;
                    if (!retry) { errors.Add($"{host}: {failure} (tried {attempt} times)"); mayPass = true; }
                }
                if (!retry) break;
                var wait = _options.RetryDelay * Math.Pow(2, attempt - 1);
                tracker.Note(label, $"Connection problem ({Short(failure)}). Trying again in {wait.TotalSeconds:0} s (try {attempt + 1} of {_options.Attempts}).", host);
                await Task.Delay(wait, cancel).ConfigureAwait(false);
            }
        }
        throw new PackDownloadException($"Could not download {label} from any source. {string.Join("; ", errors)}. Check the internet connection and try again; the download continues from where it stopped.", mayPass);
    }

    private async Task DownloadAsync(Candidate candidate, string label, string part, Tracker tracker, CancellationToken cancel)
    {
        string host = Host(candidate.Url);
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > candidate.Size) { File.Delete(part); have = 0; }
        if (have == candidate.Size) { tracker.Update(label, have, candidate.Size, host, force: true); return; }     // fully there (an earlier run was stopped while checking or unpacking)

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(_options.StallTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(part); throw new IOException("the source refused to resume; starting again"); }
        response.EnsureSuccessStatusCode();
        bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
        if (!resumed) have = 0;                     // the source ignored the range: the whole file comes
        await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 17];
        long done = have;
        tracker.Update(label, done, candidate.Size, host, force: true);
        int read;
        while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
        {
            stall.CancelAfter(_options.StallTimeout);
            await output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
            done += read;
            tracker.Received(read);
            tracker.Update(label, done, candidate.Size, host);
            if (done > candidate.Size) break;       // another file than the one expected, however long it is: no more of it
        }
        tracker.Update(label, done, candidate.Size, host, force: true);
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;

    private static string Short(string s) => s.Length > 90 ? s[..90] + "…" : s;

    /// <summary>Progress across everything the pack downloads, with a smoothed speed and the time left.</summary>
    private sealed class Tracker(long total, IProgress<PackProgress>? progress)
    {
        private long _finished;                 // bytes of units completed
        private long _current;                  // bytes of the unit in progress
        private long _currentSize;
        private long _session;                  // bytes received since this install started (resumed bytes are not speed)
        private double _speed;
        private long _sampleBytes;
        private long _sampleAt;
        private long _lastReport = long.MinValue;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public void Received(int n) => _session += n;

        public void Finish(long size) { _finished += size; _current = 0; }

        public void Update(string label, long bytes, long size, string host, bool force = false)
        {
            _current = bytes;
            _currentSize = size;
            long now = _clock.ElapsedMilliseconds;
            if (now - _sampleAt >= 500)
            {
                double instant = (_session - _sampleBytes) * 1000.0 / Math.Max(1, now - _sampleAt);
                _speed = _speed == 0 ? instant : _speed * 0.7 + instant * 0.3;
                _sampleBytes = _session;
                _sampleAt = now;
            }
            if (!force && now - _lastReport < 100) return;
            _lastReport = now;
            Report(label, host, null);
        }

        public void Note(string label, string note, string host = "") => Report(label, host, note);

        private void Report(string label, string host, string? note)
        {
            if (progress is null) return;
            long done = _finished + _current;
            TimeSpan? remaining = _speed >= 1 && total > done ? TimeSpan.FromSeconds((total - done) / _speed) : null;
            progress.Report(new PackProgress(label, _current, _currentSize, done, total, host, _speed, remaining, note));
        }
    }
}
