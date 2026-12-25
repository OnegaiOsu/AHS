using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HSAssist.Core.Packs;

namespace HSAssist.Core.Updates;

/// <summary>A newer release that can be installed: its installer, with the size and SHA-256 GitHub lists for it.</summary>
public sealed record AppUpdate(AppVersion Version, string Title, string Notes, string Page, string FileName, string Url, long Size, string Sha256)
{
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
/// two of them: the whole one, and a smaller one without the models for a copy that has them (<see cref="ModelMark"/>).
/// </summary>
public sealed partial class UpdateFeed(HttpClient? client = null, string? releases = null, string? downloads = null)
{
    public const string GitHubReleases = "https://api.github.com/repos/OnegaiOsu/AHS/releases?per_page=30";
    public const string GitHubDownloads = "https://github.com/OnegaiOsu/AHS/releases/download/";
    public const string ReleasesPage = "https://github.com/OnegaiOsu/AHS/releases";

    private readonly HttpClient _http = client ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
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
        string json;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _releases);
            request.Headers.UserAgent.ParseAdd("AHS");           // GitHub refuses a request without one
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new UpdateCheckException("GitHub is limiting requests. Try again in an hour.");
            if (!response.IsSuccessStatusCode) throw new UpdateCheckException($"GitHub answered {(int)response.StatusCode}.");
            json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        }
        catch (HttpRequestException e) { throw new UpdateCheckException($"GitHub could not be reached: {e.Message}"); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new UpdateCheckException("GitHub did not answer in time."); }
        return Pick(json, current, _downloads, models);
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
                setup.Name!, setup.Url!, setup.Size, setup.Digest!["sha256:".Length..].ToLowerInvariant());
        }
        return best;
    }

    private static bool Usable(Asset a, string downloads) =>
        a.State == "uploaded" && a.Size > 0
        && a.Url?.StartsWith(downloads, StringComparison.Ordinal) == true
        && a.Digest is { Length: 71 } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest[7..].All(char.IsAsciiHexDigit);
}

/// <summary>The downloaded installers: %LocalAppData%\HSAssist\updates\&lt;version&gt;\.</summary>
public static class UpdateFolder
{
    /// <summary>Removes installers that are no longer needed: every version folder but <paramref name="keep"/> that is not after <paramref name="current"/>, or all others when one is kept.</summary>
    public static void Clean(string folder, AppVersion current, AppVersion? keep = null)
    {
        if (!Directory.Exists(folder)) return;
        foreach (string dir in Directory.GetDirectories(folder))
        {
            if (AppVersion.TryParse(Path.GetFileName(dir)) is not { } version) continue;        // not ours
            if (keep is null ? version.CompareTo(current) > 0 : version.CompareTo(keep) == 0) continue;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "AHS-*.exe*")) File.Delete(file);
                Directory.Delete(dir);           // only when nothing else is in it
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use: next time */ }
        }
    }

    /// <summary>What the installer is started with: no questions, wait for this process to end, then open the app again.</summary>
    public static string SetupArguments(int processId) => $"/SILENT /SP- /NORESTART /AHSUPDATE=1 /AHSPID={processId}";
}
