using System.Security.Cryptography;
using System.Text;
using HSAssist.Core.IO;

namespace HSAssist.Osu;

/// <summary>
/// Files of the project's osu folder that say something about one mapset: the numbers its sounds have, what its files hold. Every
/// version has the one of the mapset that was last written (or looked at) in the osu folder itself. When another mapset's takes
/// its place, it is put aside into a folder of its mapset's own, for the next time that one is exported to.
/// </summary>
public static class PerMapset
{
    private const string Folder = "mapsets";

    /// <summary>Where a mapset's file is while another's is in the osu folder.</summary>
    public static string PathOf(string workFolder, string mapset, string name) => Path.Combine(workFolder, Folder, KeyOf(workFolder, mapset), name);

    private static string KeyOf(string workFolder, string mapset) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FolderOf(mapset, workFolder).ToUpperInvariant())))[..16].ToLowerInvariant();

    /// <summary>A mapset's folder as it is compared with others.</summary>
    /// <param name="project">The folder of the project it stands in (or one in it).</param>
    public static string FolderOf(string mapset, string project) => PathRule.Full(mapset, project).TrimEnd('\\', '/');

    /// <summary>Puts the file in the osu folder aside, as this mapset's.</summary>
    public static void PutAside(string workFolder, string mapset, string name)
    {
        string file = Path.Combine(workFolder, name), aside = PathOf(workFolder, mapset, name);
        if (!File.Exists(file)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        AtomicFile.Write(aside, temp => File.Copy(file, temp, overwrite: true));
    }

    /// <summary>The mapset's own file is the one in the osu folder now.</summary>
    public static void TakenBack(string workFolder, string mapset, string name)
    {
        string aside = PathOf(workFolder, mapset, name);
        if (!File.Exists(aside)) return;
        File.Delete(aside);
        try { Directory.Delete(Path.GetDirectoryName(aside)!); }
        catch (IOException) { /* it has another of the mapset's files */ }
    }
}
