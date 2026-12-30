using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HSAssist.Core.Updates;

/// <summary>
/// An installer's signature: a small file beside it in the release, named as it is with ".sig" at the end. It is made on the maker's
/// own computer (ECDSA P-256 with SHA-256, in Base64), so nobody who can only change the release can make one.
/// </summary>
public static class UpdateSignature
{
    public const string Ending = ".sig";
    /// <summary>One has 88 characters. What is much longer is something else, and is not read.</summary>
    public const int MostBytes = 1024;

    /// <summary>What is signed: not the installer alone, but also what it is, so an older one can't be passed off as a new version.</summary>
    public static byte[] Text(AppVersion version, string fileName, long size, string sha256) => Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"AHS update\nversion {version}\nfile {fileName}\nsize {size}\nsha256 {sha256.ToLowerInvariant()}\n"));

    /// <summary>One of the keys made this signature for this text. None, or what is no signature or no key, does not fit.</summary>
    public static bool Fits(string? signature, byte[] text, IEnumerable<string> keys)
    {
        if (Bytes(signature) is not { Length: > 0 } signed) return false;
        foreach (string key in keys)
        {
            if (Bytes(key) is not { } known) continue;
            using var ecdsa = ECDsa.Create();
            try
            {
                ecdsa.ImportSubjectPublicKeyInfo(known, out _);
                if (ecdsa.VerifyData(text, signed, HashAlgorithmName.SHA256)) return true;
            }
            catch (CryptographicException) { /* no key: the next one */ }
        }
        return false;
    }

    private static byte[]? Bytes(string? base64)
    {
        try { return base64 is null ? null : Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }
}
