using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AHS.Core.Packs;

namespace AHS.Core.Updates;

/// <summary>A newer release that can be installed: its installer, with the size and SHA-256 GitHub lists for it.</summary>
public sealed record AppUpdate(AppVersion Version, string Title, string Notes, string Page, string FileName, string Url, long Size, string Sha256)
{
    /// <summary>Where the installer's signature is, if the release has one.</summary>
    public string? SignatureUrl { get; init; }
    /// <summary>The signature, once it was asked for (<see cref="UpdateFeed.SignatureAsync"/>).</summary>
    public string? Signature { get; init; }

    /// <summary>The signature is there and one of these keys made it, for a file of this version and name with this size and SHA-256.</summary>
    public bool IsSigned(long size, string sha256, IEnumerable<string> keys) => UpdateSignature.Fits(Signature, UpdateSignature.Text(Version, FileName, size, sha256), keys);

    /// <summary>The installer as a one-file pack, so it downloads as the components do (resumed, retried, checked).</summary>
    public PackInfo AsPack() => new("update", $"AHS {Version}", "", PackInfo.Models, [new PackFile($"{Version}/{FileName}", Size, Sha256, [Url])]);

    /// <summary>Without the models: only for a copy that has them.</summary>
    public bool IsSmall => FileName.StartsWith($"AHS-{Version}-update-", StringComparison.Ordinal);

    /// <summary>Where the installer is kept inside the updates folder.</summary>
    public string PathIn(string folder) => Path.Combine(folder, Version.ToString(), FileName);
}

/// <summary>The releases could not be read; the message says why, for the user.</summary>
public sealed class UpdateCheckException(string message) : IOException(message);

/// <summary>
/// Looks for a newer release on GitHub. Only a published release counts whose installer is fully uploaded, comes from
/// this repository's own downloads and has a SHA-256; a pre-release only when the running version is one itself. A release has
/// two of them: the whole one, and a smaller one without the models for a copy that has them (<see cref="ModelMark"/>). Each may have
/// its signature beside it (<see cref="UpdateSignature"/>).
/// </summary>
public sealed partial class UpdateFeed(HttpClient? client = null, string? releases = null, string? downloads = null)
{
    public const string GitHubReleases = "https://api.github.com/repos/OnegaiOsu/AHS/releases?per_page=30";
    public const string GitHubDownloads = "https://github.com/OnegaiOsu/AHS/releases/download/";
    public const string ReleasesPage = "https://github.com/OnegaiOsu/AHS/releases";

    private readonly HttpClient _http = client ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string _releases = releases ?? GitHubReleases, _downloads = downloads ?? GitHubDownloads;

    [GeneratedRegex(@"^AHS-[0-9A-Za-z.\-]{1,60}-setup\.exe$")]
    private static partial Regex InstallerName();

    /// <summary>What the small installer of a version is called: not as the whole one, or a copy from before there was one would take it.</summary>
    public static string SmallName(AppVersion version, string models) => $"AHS-{version}-update-{models}.exe";

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? Url);

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("html_url")] string? Page,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool PreRelease,
        [property: JsonPropertyName("assets")] List<Asset>? Assets);

    /// <summary>The newest release after <paramref name="current"/>, or null when there is none.</summary>
    /// <param name="models">The mark of the models this copy came with (null: it has none, and needs the whole installer).</param>
    public async Task<AppUpdate?> NewerAsync(AppVersion current, string? models = null, CancellationToken cancel = default)
    {
        string json = await GetAsync(_releases, "application/vnd.github+json", (content, until) => content.ReadAsStringAsync(until), cancel).ConfigureAwait(false);
        return Pick(json, current, _downloads, models);
    }

    /// <summary>The signature beside an update's installer, or null when the release has none. Whether it fits is <see cref="AppUpdate.IsSigned"/>.</summary>
    public async Task<string?> SignatureAsync(AppUpdate update, CancellationToken cancel = default)
    {
        if (update.SignatureUrl is not { } url) return null;
        return await GetAsync(url, "application/octet-stream", async (content, until) =>
        {
            await using var from = await content.ReadAsStreamAsync(until).ConfigureAwait(false);
            byte[] start = new byte[UpdateSignature.MostBytes];
            return Encoding.ASCII.GetString(start, 0, await from.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, until).ConfigureAwait(false));
        }, cancel).ConfigureAwait(false);
    }

    private async Task<string> GetAsync(string url, string accept, Func<HttpContent, CancellationToken, Task<string>> read, CancellationToken cancel)
    {
        // From the question to the answer's last byte.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("AHS");           // GitHub refuses a request without one
            request.Headers.Accept.ParseAdd(accept);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new UpdateCheckException("GitHub is limiting requests. Try again in an hour.");
            if (!response.IsSuccessStatusCode) throw new UpdateCheckException($"GitHub answered {(int)response.StatusCode}.");
            return await read(response.Content, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException and not UpdateCheckException) { throw new UpdateCheckException($"GitHub could not be reached: {e.Message}"); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new UpdateCheckException("GitHub did not answer in time."); }
    }

    /// <summary>The newest usable release in GitHub's list after <paramref name="current"/>.</summary>
    internal static AppUpdate? Pick(string json, AppVersion current, string downloads, string? models = null)
    {
        List<Release> list;
        try { list = JsonSerializer.Deserialize<List<Release>>(json) ?? []; }
        catch (JsonException) { throw new UpdateCheckException("GitHub's answer could not be read."); }
        AppUpdate? best = null;
        foreach (var r in list)
        {
            if (r.Draft || AppVersion.TryParse(r.Tag) is not { } version || version.CompareTo(current) <= 0) continue;
            if ((r.PreRelease || version.IsPreRelease) && !current.IsPreRelease) continue;
            if (best is not null && version.CompareTo(best.Version) <= 0) continue;
            var whole = r.Assets?.FirstOrDefault(a => a.Name is { } n && InstallerName().IsMatch(n) && Usable(a, downloads));
            var small = models is null ? null : r.Assets?.FirstOrDefault(a => a.Name == SmallName(version, models) && Usable(a, downloads));
            if ((small ?? whole) is not { } setup) continue;
            best = new(version, r.Name is { Length: > 0 } name ? name : $"AHS {version}", (r.Body ?? "").Trim(), r.Page ?? ReleasesPage,
                setup.Name!, setup.Url!, setup.Size, setup.Digest!["sha256:".Length..].ToLowerInvariant())
            {
                SignatureUrl = r.Assets!.FirstOrDefault(a => a.Name == setup.Name + UpdateSignature.Ending && a.Size <= UpdateSignature.MostBytes && Ours(a, downloads))?.Url,
            };
        }
        return best;
    }

    private static bool Usable(Asset a, string downloads) =>
        Ours(a, downloads)
        && a.Digest is { Length: 71 } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest[7..].All(char.IsAsciiHexDigit);

    /// <summary>Fully uploaded, and one of this repository's own downloads.</summary>
    private static bool Ours(Asset a, string downloads) => a.State == "uploaded" && a.Size > 0 && a.Url?.StartsWith(downloads, StringComparison.Ordinal) == true;
}

/// <summary>The downloaded installers: %LocalAppData%\AHS\updates\&lt;version&gt;\.</summary>
public static class UpdateFolder
{
    /// <summary>Removes installers that are no longer needed: every version folder but <paramref name="keep"/> that is not after <paramref name="current"/>, or all others when one is kept.</summary>
    /// <returns>False: one of them is in use, as one that still runs is, and is still there.</returns>
    public static bool Clean(string folder, AppVersion current, AppVersion? keep = null)
    {
        if (!Directory.Exists(folder)) return true;
        bool all = true;
        foreach (string dir in Directory.GetDirectories(folder))
        {
            if (AppVersion.TryParse(Path.GetFileName(dir)) is not { } version) continue;        // not ours
            if (keep is null ? version.CompareTo(current) > 0 : version.CompareTo(keep) == 0) continue;
            try
            {
                foreach (string file in Installers(dir)) File.Delete(file);
                Directory.Delete(dir);           // only when nothing else is in it
            }
            // Something else in the folder keeps it, but no installer.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { all &= !Installers(dir).Any(); }
        }
        return all;
    }

    private static string[] Installers(string dir)
    {
        try { return Directory.GetFiles(dir, "AHS-*.exe*"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>What the installer is started with: no questions, wait for this process to end, then open the app again.</summary>
    public static string SetupArguments(int processId) => $"/SILENT /SP- /NORESTART /AHSUPDATE=1 /AHSPID={processId}";
}
