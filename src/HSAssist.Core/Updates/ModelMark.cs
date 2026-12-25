using System.Security.Cryptography;
using System.Text;

namespace HSAssist.Core.Updates;

/// <summary>
/// The models that came with AHS, as one short mark of their names and sizes. An update without models carries the mark of those it was
/// made with in its name, so only a copy that has the very same ones takes it, and any other takes the whole installer.
/// </summary>
public static class ModelMark
{
    /// <summary>
    /// The mark of a models folder, or null when there is nothing in it. installer\build.ps1 works it out in the same way: a line for each
    /// file, its path in lower case with slashes, "|" and its bytes, in the order of their characters; then the first 8 digits of their SHA-256.
    /// </summary>
    public static string? Of(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var files = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .Select(f => $"{Path.GetRelativePath(folder, f.FullName).Replace('\\', '/').ToLowerInvariant()}|{f.Length}").Order(StringComparer.Ordinal).ToList();
            return files.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files))))[..8].ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
