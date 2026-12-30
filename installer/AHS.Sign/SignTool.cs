using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HSAssist.Core.Updates;

namespace HSAssist.Sign;

/// <summary>
/// The maker's side of <see cref="UpdateSignature"/>: a key in a file with a password, kept outside the repository, and the signatures made with it.
/// </summary>
/// <param name="password">Asks for a password; null when there is nobody to answer.</param>
/// <param name="accepted">The keys the app accepts, as it is built from here.</param>
/// <param name="list">UpdateKeys.cs, where a new key's public part goes. Null: it is only shown.</param>
public sealed partial class SignTool(Func<string, string?> password, Action<string> say, IReadOnlyList<string> accepted, string? list)
{
    public const string KeyName = "ahs-update-key.pem";
    public const int ShortestPassword = 12;

    private const string Help = """
        sign.ps1 new-key <folder>                 makes a key in a folder outside the repository and the build
        sign.ps1 sign <key file> <installer>...   writes <installer>.sig beside each
        sign.ps1 check <installer>...             says whether AHS would take them
        """;

    /// <summary>Something that is not done, and why.</summary>
    private sealed class RefusedException(string message) : Exception(message);

    /// <summary>0 when all of it is done, or right.</summary>
    public int Run(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["new-key", var folder]: NewKey(folder); return 0;
                case ["sign", var key, _, ..]: Sign(key, args[2..]); return 0;
                case ["check", _, ..]: return args[1..].Count(file => !Check(file)) == 0 ? 0 : 1;
                default: say(Help); return 2;
            }
        }
        catch (Exception e) when (e is RefusedException or IOException or UnauthorizedAccessException or ArgumentException) { say(e.Message); return 1; }
    }

    private void NewKey(string folder)
    {
        folder = Path.GetFullPath(folder);
        Outside(folder);
        string file = Path.Combine(folder, KeyName);
        if (File.Exists(file)) throw new RefusedException($"There is a key already: {file}. Nothing was changed.");
        string secret = Asked($"New password (at least {ShortestPassword} characters)");
        if (secret.Length < ShortestPassword) throw new RefusedException($"The password needs at least {ShortestPassword} characters. Nothing was made.");
        if (Asked("The same again") != secret) throw new RefusedException("The two passwords differ. Nothing was made.");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string open = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        string pem = key.ExportEncryptedPkcs8PrivateKeyPem(secret, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
        Directory.CreateDirectory(folder);
        // Never over another file. What stands above the key in it is for people, and not secret.
        using (var to = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
            to.Write($"AHS update key {Name(open)}. Keep this file and its password to yourself.\nPublic part: {open}\n\n{pem}\n");
        using (var again = Read(file, secret))
            if (Convert.ToBase64String(again.ExportSubjectPublicKeyInfo()) != open) throw new RefusedException($"The key can't be read back from {file}. Delete it and try again.");
        say($"Key {Name(open)} is in {file}");
        say(Listed(open) ? $"Its public part is in {list}. Commit that file: copies of AHS built with it install only signed updates." : $"Add this line to the list in UpdateKeys.cs:\n{Line(open)}");
    }

    private void Sign(string keyFile, string[] installers)
    {
        keyFile = Path.GetFullPath(keyFile);
        if (!File.Exists(keyFile)) throw new RefusedException($"The key file is missing: {keyFile}");
        Outside(Path.GetDirectoryName(keyFile)!);
        // All of them first, so that a wrong name doesn't leave half of them signed.
        var texts = installers.Select(file => (File: file, Text: TextOf(file))).ToList();
        using var key = Unlocked(keyFile);
        string open = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        foreach (var (file, text) in texts)
        {
            File.WriteAllText(file + UpdateSignature.Ending, Convert.ToBase64String(key.SignData(text, HashAlgorithmName.SHA256)) + "\n");
            say($"Signed: {file}{UpdateSignature.Ending}");
        }
        if (!accepted.Contains(open)) say($"Note: key {Name(open)} is not in UpdateKeys.cs. Only copies of AHS that have it take these.");
    }

    private bool Check(string file)
    {
        byte[] text = TextOf(file);
        string signature = file + UpdateSignature.Ending;
        string? wrong = accepted.Count == 0 ? "UpdateKeys.cs has no key yet, so AHS looks for no signature"
            : !File.Exists(signature) ? "not signed"
            : !UpdateSignature.Fits(File.ReadAllText(signature), text, accepted) ? "the signature is wrong, or its key is not in UpdateKeys.cs" : null;
        say($"{Path.GetFileName(file)}: {wrong ?? "signed, AHS takes it"}");
        return wrong is null;
    }

    [GeneratedRegex(@"^AHS-(?<version>.+)-(?:setup|update-[0-9a-f]{8})\.exe$")] private static partial Regex InstallerName();

    /// <summary>What is signed of an installer. Its version is the one in its name: the one its release is tagged with.</summary>
    private static byte[] TextOf(string file)
    {
        string name = Path.GetFileName(file);
        if (InstallerName().Match(name) is not { Success: true } m || AppVersion.TryParse(m.Groups["version"].Value) is not { } version)
            throw new RefusedException($"{name} is not named as an installer of AHS is.");
        if (!File.Exists(file)) throw new RefusedException($"The installer is missing: {file}");
        using var read = File.OpenRead(file);
        return UpdateSignature.Text(version, name, read.Length, Convert.ToHexString(SHA256.HashData(read)));
    }

    private ECDsa Unlocked(string keyFile)
    {
        for (int tries = 3; ; tries--)
        {
            try { return Read(keyFile, Asked($"Password of {Path.GetFileName(keyFile)}")); }
            catch (CryptographicException) when (tries > 1) { say("That password doesn't open the key. Try again."); }
            catch (CryptographicException) { throw new RefusedException("That password doesn't open the key. Nothing was signed."); }
        }
    }

    private static ECDsa Read(string keyFile, string secret)
    {
        var key = ECDsa.Create();
        try { key.ImportFromEncryptedPem(File.ReadAllText(keyFile), secret); return key; }
        catch (ArgumentException) { key.Dispose(); throw new RefusedException($"There is no key in {keyFile}"); }
        catch { key.Dispose(); throw; }
    }

    private string Asked(string question) => password(question) ?? throw new RefusedException("No password was given.");

    /// <summary>What a key is called, in its file and in the list: the start of its public part's SHA-256.</summary>
    public static string Name(string open) => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(open)))[..8].ToLowerInvariant();

    private static string Line(string open) => $"        \"{open}\",       // key {Name(open)}";

    /// <summary>Puts a key into the app's list, as its last one.</summary>
    private bool Listed(string open)
    {
        if (list is null || !File.Exists(list)) return false;
        string source = File.ReadAllText(list), line = source.Contains("\r\n") ? "\r\n" : "\n";
        int end = source.IndexOf(line + "    ];", StringComparison.Ordinal);
        if (end < 0) return false;
        File.WriteAllText(list, source.Insert(end, line + Line(open)));
        return true;
    }

    /// <summary>The folder of the source this is in, or null.</summary>
    public static string? RepositoryOf(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln")) || Path.Exists(Path.Combine(dir.FullName, ".git"))) return dir.FullName;
        return null;
    }

    /// <summary>The main checkout of a repository, also of a worktree, which has a file .git that leads there.</summary>
    private static string MainOf(string repository)
    {
        string git = Path.Combine(repository, ".git");
        return File.Exists(git) && WorktreeOf().Match(File.ReadAllText(git)) is { Success: true } m ? Path.GetFullPath(m.Groups["main"].Value, repository) : repository;
    }

    [GeneratedRegex(@"^gitdir: (?<main>.+)[\\/]\.git[\\/]worktrees[\\/]")] private static partial Regex WorktreeOf();

    /// <summary>A key in a repository is committed or published one day, and what is in the build folder is cleared or packed.</summary>
    private void Outside(string folder)
    {
        string real = Real(folder);
        if ((RepositoryOf(folder) ?? RepositoryOf(real)) is { } root) throw new RefusedException($"{folder} is inside the repository {root}. Keep the key outside of it.");
        if ((BuildOf(folder) ?? BuildOf(real)) is { } build) throw new RefusedException($"{folder} is inside the build folder {build}. Keep the key outside of it.");
    }

    /// <summary>The folder build.ps1 fills that this is in, or null: the one it takes by itself, beside the main checkout, or any that has what it makes.</summary>
    private string? BuildOf(string folder)
    {
        string? usual = list is not null && RepositoryOf(Path.GetDirectoryName(list)!) is { } root ? Path.Combine(Path.GetDirectoryName(MainOf(root)) ?? root, "HSAssist-alpha") : null;
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            if (string.Equals(dir.FullName, usual, StringComparison.OrdinalIgnoreCase) || Directory.Exists(Path.Combine(dir.FullName, "publish", "pluginhost"))) return dir.FullName;
        return null;
    }

    /// <summary>Where a folder really is: each link on the way to it is followed.</summary>
    private static string Real(string folder)
    {
        if (Path.GetDirectoryName(folder) is not { } above) return folder;
        string here = Path.Combine(Real(above), Path.GetFileName(folder));
        return Directory.Exists(here) && Directory.ResolveLinkTarget(here, returnFinalTarget: true) is { } target ? target.FullName : here;
    }
}
