using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace AHS.Core.Packs;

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
/// wrong file is skipped for the next one, which never adds to what it left of another file; one whose own archive is
/// larger than the room there is is passed over. A resumed file that turns
/// out wrong is fetched once more from its beginning. A file already there and right is not fetched again.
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
        if (pack.Disabled is { } why) throw new PackUnavailableException($"{pack.Title} can't be downloaded yet: {why}");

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
            var (_, part) = await FetchAsync(file.Path, dest + ".part", file.Urls.Select(u => new Candidate(u, file.Size, file.Sha256)).ToList(), tracker, cancel).ConfigureAwait(false);
            File.Move(part, dest, overwrite: true);
            tracker.Finish(file.Size);
        }
        for (int i = 0; i < archives.Count; i++)
            await InstallArchiveAsync(archives[i].Archive, archives[i].Files, targetRoot, archives.Skip(i).Sum(a => a.Files.Sum(f => f.Size)), tracker, cancel).ConfigureAwait(false);
    }

    private static string Gigabytes(long bytes) => (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What an earlier run has left of the downloads, from the sources tried first: it takes its place already.</summary>
    private static long Begun(string root, IEnumerable<PackFile> plain, IEnumerable<PackArchive> archives) =>
        plain.Select(f => DestOf(root, f) + ".part").Concat(archives.Select(a => PartOf(root, a))).Select(part => new FileInfo(part)).Where(part => part.Exists).Sum(part => part.Length);

    private static string PartOf(string root, PackArchive archive) => Path.Combine(root, ArchiveFolder, archive.Id + ".zip.part");

    private static string DestOf(string root, PackFile file) => Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsInstalled(PackFile file, string dest) =>
        File.Exists(dest) && new FileInfo(dest).Length == file.Size && PackStore.Sha256Of(dest) == file.Sha256.ToLowerInvariant();

    // ---- archives

    /// <param name="beside">What the files that are still to come take.</param>
    private async Task InstallArchiveAsync(PackArchive archive, List<PackFile> files, string targetRoot, long beside, Tracker tracker, CancellationToken cancel)
    {
        string folder = Path.Combine(targetRoot, ArchiveFolder);
        Directory.CreateDirectory(folder);
        var (used, part) = await FetchAsync(archive.Id, PartOf(targetRoot, archive), archive.Sources.Select(s => new Candidate(s.Url, s.Size, s.Sha256)).ToList(), tracker, cancel, beside).ConfigureAwait(false);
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

    /// <summary>The download can't go on from what is there.</summary>
    private sealed class StartsOverException() : IOException("the download starts over");

    /// <summary>
    /// Where a candidate's bytes wait: those that are the same file as the first share <paramref name="part"/>, so one goes on where another
    /// stopped. Another file (a source's own archive of the same content) has one of its own.
    /// </summary>
    private static string PartFor(string part, Candidate candidate, Candidate first) =>
        string.Equals(candidate.Sha256, first.Sha256, StringComparison.OrdinalIgnoreCase) ? part : Path.ChangeExtension(part, $".{candidate.Sha256[..Math.Min(8, candidate.Sha256.Length)].ToLowerInvariant()}.part");

    /// <summary>
    /// Whether another source's own archive has room (null: it has, or else what it says instead). What the other sources left goes when that
    /// makes the room.
    /// </summary>
    private string? NoRoom(string part, IEnumerable<string> others, long size, long beside)
    {
        long need = size + beside, had = LengthOf(part);
        if (_options.FreeSpace(Path.GetDirectoryName(part)!) is not { } free || free >= need - had) return null;
        var left = others.Where(o => LengthOf(o) > 0).ToList();
        if (free + left.Sum(LengthOf) < need - had) return $"its archive needs {Gigabytes(need)} GB on {Path.GetPathRoot(Path.GetFullPath(part))}, which has {Gigabytes(free)} GB left";
        left.ForEach(File.Delete);
        return null;
    }

    private static long LengthOf(string file) => new FileInfo(file) is { Exists: true } there ? there.Length : 0;

    /// <summary>Fetches the first candidate that arrives with the right size and SHA-256; returns it and the file it is in.</summary>
    /// <param name="beside">The room that is needed beside the file.</param>
    private async Task<(Candidate Used, string Part)> FetchAsync(string label, string firstPart, IReadOnlyList<Candidate> candidates, Tracker tracker, CancellationToken cancel, long beside = 0)
    {
        if (candidates.Count == 0) throw new PackDownloadException($"{label} has no source to download from.");
        Directory.CreateDirectory(Path.GetDirectoryName(firstPart)!);
        var errors = new List<string>();
        bool mayPass = false;
        var parts = candidates.Select(c => PartFor(firstPart, c, candidates[0])).Distinct().ToList();
        foreach (var candidate in candidates)
        {
            string host = Host(candidate.Url), part = PartFor(firstPart, candidate, candidates[0]);
            bool startedOver = false;
            // For the first one's there is: that was looked for before anything was fetched.
            if (part != firstPart && NoRoom(part, parts.Where(p => p != part), candidate.Size, beside) is { } why) { errors.Add($"{host}: {why}"); continue; }
            tracker.Other(candidate.Size - candidates[0].Size);
            for (int attempt = 1; attempt <= _options.Attempts; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                string failure;
                bool retry;
                try
                {
                    bool resumed = await DownloadAsync(candidate, label, part, tracker, cancel).ConfigureAwait(false);
                    long length = new FileInfo(part).Length;
                    if (length < candidate.Size) throw new IOException($"the transfer ended after {length} of {candidate.Size} bytes");
                    tracker.Note(label, "Checking the download", host);
                    if (length > candidate.Size || PackStore.Sha256Of(part) != candidate.Sha256.ToLowerInvariant())
                    {
                        File.Delete(part);           // a wrong file must not be resumed by the next source
                        // What was there before may have been the wrong part of it.
                        if (resumed && !startedOver) throw new StartsOverException();
                        errors.Add($"{host}: the file's checksum does not match (a corrupt or different file)");
                        break;
                    }
                    foreach (string other in parts) if (other != part) File.Delete(other);
                    return (candidate, part);
                }
                catch (StartsOverException) when (!startedOver)
                {
                    startedOver = true;
                    attempt = 0;                     // with all its tries, but only once
                    tracker.Note(label, "Starting the download over", host);
                    continue;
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
                tracker.Note(label, $"Connection problem ({Short(failure)}). Next try in {wait.TotalSeconds:0} s ({attempt + 1} of {_options.Attempts}).", host);
                await Task.Delay(wait, cancel).ConfigureAwait(false);
            }
        }
        throw new PackDownloadException($"Could not download {label}: {string.Join("; ", errors)}. Try again: it continues where it stopped.", mayPass);
    }

    /// <returns>Whether the file goes on from bytes that were there before.</returns>
    private async Task<bool> DownloadAsync(Candidate candidate, string label, string part, Tracker tracker, CancellationToken cancel)
    {
        string host = Host(candidate.Url);
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > candidate.Size) { File.Delete(part); have = 0; }
        if (have == candidate.Size) { tracker.Update(label, have, candidate.Size, host, force: true); return true; }     // fully there (an earlier run was stopped while checking or unpacking)

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(_options.StallTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
        // Or it sends another part of the file than the one asked for, or of a file of another size.
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
            || resumed && !(response.Content.Headers.ContentRange is { From: { } at } range && at == have && (range.Length ?? candidate.Size) == candidate.Size))
        {
            File.Delete(part);
            throw new StartsOverException();
        }
        response.EnsureSuccessStatusCode();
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
        return have > 0;
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;

    private static string Short(string s) => s.Length > 90 ? s[..90] + "…" : s;

    /// <summary>Progress across everything the pack downloads, with a smoothed speed and the time left.</summary>
    private sealed class Tracker(long total, IProgress<PackProgress>? progress)
    {
        private long _total = total;
        private long _more;                     // the unit in progress comes in another size than was counted on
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

        /// <summary>The unit in progress comes from a source that has it in another size: so many bytes more than was counted on.</summary>
        public void Other(long more) => _more = more;

        public void Finish(long size) { _finished += size; _total += _more; _current = _more = 0; }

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
            long done = _finished + _current, size = _total + _more;
            TimeSpan? remaining = _speed >= 1 && size > done ? TimeSpan.FromSeconds((size - done) / _speed) : null;
            progress.Report(new PackProgress(label, _current, _currentSize, done, size, host, _speed, remaining, note));
        }
    }
}
