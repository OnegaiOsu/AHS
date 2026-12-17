using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace HSAssist.Core.Packs;

/// <param name="File">The file being fetched.</param>
/// <param name="FileBytes">Bytes of this file so far.</param>
/// <param name="TotalBytes">Bytes of the whole pack so far (earlier files included).</param>
public sealed record PackProgress(string File, long FileBytes, long FileSize, long TotalBytes, long PackSize, string Source);

/// <summary>No source (mirror) gave a file whose size and SHA-256 match.</summary>
public sealed class PackDownloadException(string message) : IOException(message);

/// <summary>The pack has no cleared source yet (see <see cref="PackInfo.Disabled"/>).</summary>
public sealed class PackUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// Downloads a pack's files: each into <c>name.part</c>, resumed with a Range request after an interruption,
/// checked against its size and SHA-256, then moved into place. A mirror that fails, is dead, or serves a
/// wrong file is skipped for the next one; a file already there and right is not fetched again.
/// </summary>
public sealed class PackDownloader(HttpClient? client = null)
{
    private readonly HttpClient _http = client ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

    public async Task InstallAsync(PackInfo pack, string targetRoot, IProgress<PackProgress>? progress = null, CancellationToken cancel = default)
    {
        if (pack.Disabled is { } why) throw new PackUnavailableException($"{pack.Title} cannot be downloaded yet: {why}");
        long before = 0, total = pack.TotalBytes;
        foreach (var file in pack.Files)
        {
            string dest = Path.Combine(targetRoot, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(dest) && new FileInfo(dest).Length == file.Size && PackStore.Sha256Of(dest) == file.Sha256.ToLowerInvariant())
            {
                before += file.Size;
                progress?.Report(new(file.Path, file.Size, file.Size, before, total, "already installed"));
                continue;
            }
            await FetchAsync(file, dest, before, total, progress, cancel).ConfigureAwait(false);
            before += file.Size;
        }
    }

    private async Task FetchAsync(PackFile file, string dest, long before, long total, IProgress<PackProgress>? progress, CancellationToken cancel)
    {
        if (file.Urls.Count == 0) throw new PackDownloadException($"{file.Path} has no source to download from.");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string part = dest + ".part";
        var errors = new List<string>();
        foreach (string url in file.Urls)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                await DownloadFromAsync(url, file, part, before, total, progress, cancel).ConfigureAwait(false);
                if (new FileInfo(part).Length != file.Size)
                    throw new IOException($"the file is {new FileInfo(part).Length} bytes, expected {file.Size}");
                if (PackStore.Sha256Of(part) != file.Sha256.ToLowerInvariant())
                {
                    File.Delete(part);           // a wrong file must not be resumed by the next source
                    throw new IOException("the file's checksum does not match (a corrupt or different file)");
                }
                File.Move(part, dest, overwrite: true);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                errors.Add($"{Host(url)}: {e.Message}");
            }
        }
        throw new PackDownloadException($"Could not download {file.Path}. {string.Join("; ", errors)}");
    }

    private async Task DownloadFromAsync(string url, PackFile file, string part, long before, long total, IProgress<PackProgress>? progress, CancellationToken cancel)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > file.Size) { File.Delete(part); have = 0; }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(part); throw new IOException("the source refused to resume; starting again from the next attempt"); }
        response.EnsureSuccessStatusCode();
        bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
        if (!resumed) have = 0;                     // the source ignored the range: the whole file comes
        await using var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 17];
        long done = have;
        int read;
        while ((read = await body.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            done += read;
            progress?.Report(new(file.Path, done, file.Size, before + done, total, Host(url)));
        }
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : url;
}
