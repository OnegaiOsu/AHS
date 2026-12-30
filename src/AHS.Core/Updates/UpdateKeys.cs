namespace HSAssist.Core.Updates;

/// <summary>
/// The public keys whose signature an update needs: one of them is enough, so a spare key can be kept elsewhere. While there is none,
/// updates are checked by the size and SHA-256 that GitHub lists. "installer\sign.ps1 new-key" adds a line. The private keys are never in here.
/// </summary>
public static class UpdateKeys
{
    public static readonly IReadOnlyList<string> Accepted =
    [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEZ2yIXBqjvJJ2wpYsy9+o+edwlWRm7Bg0kfoxv++rTsGP1Kt6Cfhp5aSA5AC+HpPWVgCtpen5H78y2Rc1Mcd9tw==",       // key 322a0ca9
    ];
}
