using System.Net;
using System.Security.Cryptography;
using HSAssist.Core.Updates;
using HSAssist.Sign;

namespace HSAssist.Tests.Updates;

/// <summary>What a signature is good for, and the tool that makes the key and the signatures. Every key in here is made for its test.</summary>
public sealed class UpdateSignatureTests : IDisposable
{
    private const string Sha = "570e7f52034f27893865eff0785cc6d6878ff64b6b05dd3558e5d2770a5972a5", Setup = "AHS-0.2.4-alpha-setup.exe", Secret = "a long enough password";
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-sign-").FullName;
    private readonly List<string> _said = [];

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static AppVersion V(string s) => AppVersion.TryParse(s) ?? throw new ArgumentException(s);
    private static string Open(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    private static string Signed(ECDsa key, byte[] text) => Convert.ToBase64String(key.SignData(text, HashAlgorithmName.SHA256));
    private static byte[] Text(string version = "0.2.4-alpha", string name = Setup, long size = 5, string sha256 = Sha) => UpdateSignature.Text(V(version), name, size, sha256);

    [Fact]
    public void A_signature_fits_its_installer_and_nothing_else()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256), spare = ECDsa.Create(ECCurve.NamedCurves.nistP256), other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string[] keys = [Open(key), Open(spare)];
        string right = Signed(key, Text());
        Assert.Equal(88, right.Length);
        Assert.True(UpdateSignature.Fits(right, Text(), keys));
        Assert.True(UpdateSignature.Fits(right + "\r\n", Text(sha256: Sha.ToUpperInvariant()), keys));
        Assert.True(UpdateSignature.Fits(Signed(spare, Text()), Text(), keys));

        Assert.False(UpdateSignature.Fits(Signed(other, Text()), Text(), keys));
        Assert.False(UpdateSignature.Fits(right, Text(version: "0.2.5-alpha"), keys));
        Assert.False(UpdateSignature.Fits(right, Text(name: "AHS-0.2.5-alpha-setup.exe"), keys));
        Assert.False(UpdateSignature.Fits(right, Text(name: "AHS-0.2.4-alpha-update-0a1b2c3d.exe"), keys));
        Assert.False(UpdateSignature.Fits(right, Text(size: 6), keys));
        Assert.False(UpdateSignature.Fits(right, Text(sha256: new string('0', 64)), keys));
    }

    [Fact]
    public void Without_a_signature_or_a_key_nothing_fits()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string right = Signed(key, Text());
        foreach (string? none in new[] { null, "", "\n", "<html>", right[..40], Convert.ToBase64String(new byte[64]), Convert.ToBase64String(new byte[3]) })
            Assert.False(UpdateSignature.Fits(none, Text(), [Open(key)]), none);
        Assert.False(UpdateSignature.Fits(right, Text(), []));
        // A line of the list that is no key doesn't let anything in, and doesn't hide the next one.
        Assert.False(UpdateSignature.Fits(right, Text(), ["", "no key", "AAAA"]));
        Assert.True(UpdateSignature.Fits(right, Text(), ["", "no key", "AAAA", Open(key)]));
    }

    [Fact]
    public void Every_key_the_app_accepts_can_be_read()
    {
        foreach (string open in UpdateKeys.Accepted)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(open), out _);
            Assert.Equal(ECCurve.NamedCurves.nistP256.Oid.Value, key.ExportParameters(false).Curve.Oid.Value);
        }
    }

    // ---- the tool

    private int Run(IReadOnlyList<string> accepted, string? list, string[] passwords, params string[] args)
    {
        _said.Clear();
        var typed = new Queue<string>(passwords);
        return new SignTool(_ => typed.TryDequeue(out var next) ? next : null, _said.Add, accepted, list).Run(args);
    }

    private string At(params string[] parts) => Path.Combine([_folder, .. parts]);

    /// <summary>The app's list in a repository of its own, and where the key goes.</summary>
    private (string List, string Keys) Repository()
    {
        Directory.CreateDirectory(At("repo", "src"));
        File.WriteAllText(At("repo", "HSAssist.sln"), "");
        File.WriteAllText(At("repo", "src", "UpdateKeys.cs"), "public static readonly IReadOnlyList<string> Accepted =\r\n    [\r\n    ];\r\n");
        return (At("repo", "src", "UpdateKeys.cs"), At("keys"));
    }

    private static string[] KeysIn(string list) => [.. File.ReadAllLines(list).Where(l => l.TrimStart().StartsWith('"')).Select(l => l.Split('"')[1])];

    [Fact]
    public void A_new_key_goes_into_the_list_and_what_it_signs_is_taken()
    {
        var (list, keys) = Repository();
        Assert.Equal(0, Run([], list, [Secret, Secret], "new-key", keys));
        string file = Path.Combine(keys, SignTool.KeyName);
        Assert.Single(KeysIn(list));
        Assert.EndsWith("    ];\r\n", File.ReadAllText(list));
        // The file has the key only behind its password, and the app's list has only the public part.
        string pem = File.ReadAllText(file);
        Assert.Contains("BEGIN ENCRYPTED PRIVATE KEY", pem);
        Assert.DoesNotContain(Secret, pem);
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(list));
        Assert.DoesNotContain(_said, s => s.Contains("PRIVATE") || s.Contains(Secret));
        // A spare one, elsewhere.
        Assert.Equal(0, Run([], list, [Secret, Secret], "new-key", At("spare")));
        Assert.Equal(2, KeysIn(list).Distinct().Count());

        string[] setups = [At(Setup), At("AHS-0.2.4-alpha-update-0a1b2c3d.exe")];
        foreach (string setup in setups) File.WriteAllBytes(setup, RandomNumberGenerator.GetBytes(5000));
        Assert.Equal(1, Run(KeysIn(list), list, [], ["check", .. setups]));
        // The password may be mistyped twice.
        Assert.Equal(0, Run(KeysIn(list), list, ["wrong", "wrong again", Secret], ["sign", file, .. setups]));
        Assert.DoesNotContain(_said, s => s.Contains("Note"));
        Assert.Equal(0, Run(KeysIn(list), list, [], ["check", .. setups]));
        foreach (string setup in setups)
        {
            var update = new AppUpdate(V("0.2.4-alpha"), "", "", "", Path.GetFileName(setup), "", 0, "") { Signature = File.ReadAllText(setup + ".sig") };
            string sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(setup)));
            Assert.True(update.IsSigned(5000, sha256, KeysIn(list)));
            Assert.False((update with { Version = V("0.2.5-alpha") }).IsSigned(5000, sha256, KeysIn(list)));
        }
        // Changed or renamed after it was signed.
        File.AppendAllText(setups[0], "x");
        Assert.Equal(1, Run(KeysIn(list), list, [], "check", setups[0]));
        File.Move(setups[1], At("AHS-0.2.5-alpha-update-0a1b2c3d.exe"));
        File.Move(setups[1] + ".sig", At("AHS-0.2.5-alpha-update-0a1b2c3d.exe.sig"));
        Assert.Equal(1, Run(KeysIn(list), list, [], "check", At("AHS-0.2.5-alpha-update-0a1b2c3d.exe")));
        // With a key that is not in the list it says so.
        Assert.Equal(0, Run([], list, [Secret], "sign", file, setups[0]));
        Assert.Contains(_said, s => s.StartsWith("Note"));
    }

    [Fact]
    public void A_key_is_never_made_in_a_repository_nor_over_another_one()
    {
        var (list, keys) = Repository();
        Directory.CreateDirectory(At("other", ".git"));
        foreach (string inside in new[] { At("repo"), At("repo", "keys", "deep"), At("other", "keys") })
        {
            Assert.Equal(1, Run([], list, [Secret, Secret], "new-key", inside));
            Assert.Contains("inside the repository", Assert.Single(_said));
        }
        // Nor in a build: the folder build.ps1 takes by itself, before there is one too, or another that has what it makes.
        Directory.CreateDirectory(At("out", "publish", "pluginhost"));
        foreach (string inside in new[] { At("HSAssist-alpha"), At("HSAssist-alpha", "keys"), At("out", "publish"), At("out", "keys") })
        {
            Assert.Equal(1, Run([], list, [Secret, Secret], "new-key", inside));
            Assert.Contains("inside the build folder", Assert.Single(_said));
        }
        Assert.Equal(1, Run([], list, ["short", "short"], "new-key", keys));
        Assert.Equal(1, Run([], list, [Secret, Secret + "x"], "new-key", keys));
        Assert.Equal(1, Run([], list, [], "new-key", keys));
        Assert.Empty(Directory.GetFiles(_folder, "*.pem", SearchOption.AllDirectories));
        Assert.Empty(KeysIn(list));

        Assert.Equal(0, Run([], list, [Secret, Secret], "new-key", keys));
        string before = File.ReadAllText(Path.Combine(keys, SignTool.KeyName));
        Assert.Equal(1, Run([], list, [Secret, Secret], "new-key", keys));
        Assert.Equal(before, File.ReadAllText(Path.Combine(keys, SignTool.KeyName)));
        Assert.Single(KeysIn(list));
    }

    [Fact]
    public void From_a_worktree_the_build_folder_is_the_one_beside_the_main_checkout()
    {
        Directory.CreateDirectory(At("repo", ".worktrees", "sprint", "src"));
        File.WriteAllText(At("repo", ".worktrees", "sprint", ".git"), $"gitdir: {At("repo").Replace('\\', '/')}/.git/worktrees/sprint\n");
        string list = At("repo", ".worktrees", "sprint", "src", "UpdateKeys.cs");
        File.WriteAllText(list, "    [\r\n    ];\r\n");
        Assert.Equal(1, Run([], list, [Secret, Secret], "new-key", At("HSAssist-alpha", "keys")));
        Assert.Contains("inside the build folder", Assert.Single(_said));
        Assert.Equal(0, Run([], list, [Secret, Secret], "new-key", At("keys")));
        Assert.Single(KeysIn(list));
    }

    [Fact]
    public void A_link_into_a_repository_is_inside_it()
    {
        var (list, _) = Repository();
        try { Directory.CreateSymbolicLink(At("elsewhere"), At("repo", "src")); }
        catch (IOException) { return; }          // Windows lets only some users make one
        Assert.Equal(1, Run([], list, [Secret, Secret], "new-key", At("elsewhere", "keys")));
        Assert.Contains("inside the repository", Assert.Single(_said));
    }

    [Fact]
    public void What_can_not_be_signed_leaves_no_signature()
    {
        var (list, keys) = Repository();
        Assert.Equal(0, Run([], list, [Secret, Secret], "new-key", keys));
        string key = Path.Combine(keys, SignTool.KeyName);
        File.WriteAllText(At(Setup), "setup");
        File.WriteAllText(At("notes.txt"), "no key");
        (string[] Passwords, string[] Args)[] refused =
        [
            (["1", "2", "3"], ["sign", key, At(Setup)]),
            ([Secret], ["sign", key, At(Setup), At("notes.txt")]),
            ([Secret], ["sign", key, At(Setup), At("AHS-0.2.4-alpha-update-0a1b2c3d.exe")]),
            ([Secret], ["sign", At("none.pem"), At(Setup)]),
            ([Secret], ["sign", At("notes.txt"), At(Setup)]),
            ([], ["sign", key, At(Setup)]),
            // A key that was moved to where it must not be.
            ([Secret], ["sign", At("repo", "moved.pem"), At(Setup)]),
            ([Secret], ["sign", At("HSAssist-alpha", "moved.pem"), At(Setup)]),
        ];
        Directory.CreateDirectory(At("HSAssist-alpha"));
        foreach (string to in new[] { "repo", "HSAssist-alpha" }) File.Copy(key, At(to, "moved.pem"));
        foreach (var (passwords, args) in refused)
        {
            Assert.Equal(1, Run(KeysIn(list), list, passwords, args));
            Assert.NotEmpty(_said);
            Assert.DoesNotContain(_said, s => s.Contains(Secret));
            Assert.Empty(Directory.GetFiles(_folder, "*.sig"));
        }
        Assert.Equal(2, Run([], list, []));
        Assert.Equal(2, Run([], list, [], "sign", key));
        Assert.Contains("new-key", Assert.Single(_said));
    }
}
